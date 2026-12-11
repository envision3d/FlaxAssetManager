using System;
using System.Linq;
using System.Threading.Tasks;
using FlaxAssetManager.Core.Tests;
using FlaxEditor;
using FlaxEditor.GUI.ContextMenu;
using FlaxAssetManager.Core.Services;
using FlaxAssetManager.UI;

namespace FlaxAssetManagerEditor
{
    /// <summary>
    /// Editor-side plugin. Registers the Flax Asset Manager window.
    /// </summary>
    public class FlaxAssetManagerEditor : EditorPlugin
    {
        public override Type GamePluginType => typeof(global::FlaxAssetManager.FlaxAssetManager);

        private FlaxAssetManagerWindow _window;
        private ManifestGeneratorWindow _generatorWindow;
        private ContextMenuButton _menuButton;
        private ContextMenuButton _menuGeneratorButton;

        /// <summary> The label used for the menu entries this plugin adds. </summary>
        private const string MenuLabel = "Flax Asset Manager";

        /// <summary>
        /// The label of the second entry, for the manifest generator. Two labels in the one menu rather than
        /// a menu of their own: both windows belong to this plugin, and a user looking for either looks here.
        /// </summary>
        private const string GeneratorMenuLabel = "Flax Manifest Generator";

        /// <summary> The top-level menu bar entry this plugin's entries live under, created on first load. </summary>
        private const string PluginsMenuLabel = "Plugins";

        public static FlaxAssetManagerEditor Instance { get; private set; }

        public SettingsService Settings { get; private set; }
        public AssetSourceManager SourceManager { get; private set; }
        public AssetInstallerService Installer { get; private set; }

        public override void InitializeEditor()
        {
            base.InitializeEditor();
            Instance = this;

            Settings = new SettingsService();
            SourceManager = new AssetSourceManager(Settings);
            Installer = new AssetInstallerService(Settings, SourceManager);
            // Defer window creation until editor is fully initialized.
            if (Editor.IsInitialized)
                CreateWindow();
            else
                Editor.InitializationEnd += OnEditorInitEnd;

            StartE2EIfRequested();
        }

        private void StartE2EIfRequested()
        {
            // The E2E harness (Core/Tests/VariantE2ETest.cs) ships inside the editor module and runs
            // ONLY with FLAX_AM_E2E=1. It cannot be gated at compile time on stock 1.13: the builder
            // offers no C# define path for plugin modules (module ScriptingAPI.Defines does not reach
            // the plugin's assembly; Target.GlobalDefinitions is native-only) - verified by probe.
            // See docs/DECISIONS.md D4.
            if (System.Environment.GetEnvironmentVariable("FLAX_AM_E2E") == "1")
                Task.Run(() => VariantE2ETest.RunAll(this));

            // The material-readiness check (Core/Tests/MaterialReadyE2ETest.cs) is gated separately so it can
            // be run on its own, without the variant harness reinstalling packs over the network.
            if (System.Environment.GetEnvironmentVariable("FLAX_AM_MATERIAL_E2E") == "1")
                Task.Run(() => MaterialReadyE2ETest.RunAll(this));

            // The generator window's layout check (Core/Tests/GeneratorWindowLayoutTest.cs) asserts the built
            // window's control tree — bands in order, nothing off-screen, nothing covering the fields — because
            // a wrongly-anchored opaque panel made it read as a blank window (D20). Runs on this thread: the
            // window it builds is GUI state.
            if (System.Environment.GetEnvironmentVariable("FLAX_AM_GEN_LAYOUT") == "1")
                GeneratorWindowLayoutTest.Run(Editor, Settings, SourceManager);
        }

        private void OnEditorInitEnd()
        {
            Editor.InitializationEnd -= OnEditorInitEnd;
            CreateWindow();
            StartE2EIfRequested();
        }

        private void CreateWindow()
        {
            _window = new FlaxAssetManagerWindow(Editor, Settings, SourceManager, Installer);
            // Hide initially; Show via the Plugins menu uses FocusOrShow which checks Visible.
            // DockWindow starts Visible=true but IsHidden due to _dockedTo==null, so force Hide.
            _window.Hide();

            // Add to the top-level Plugins menu for reopening - ensure no duplicates.
            try
            {
                // GetOrAdd, like UIModule.AddMenuButton does: the first load creates the top-level
                // button, a hot-reload finds the one already there and only refreshes its items.
                var pluginsButton = Editor.UI.MainMenu.GetButton(PluginsMenuLabel) ?? Editor.UI.MainMenu.AddButton(PluginsMenuLabel);
                var menu = pluginsButton.ContextMenu;
                // Drop the entries this plugin added before (a script hot-reload loses the
                // references - the buttons are found by text).
                DisposeMenuEntries(menu);
                _menuButton = menu.AddButton(MenuLabel, () =>
                {
                    if (_window == null) return;
                    // Use IsHidden (Visible && docked check) explicitly; FocusOrShow checks Visible only.
                    if (_window.IsHidden)
                        _window.Show();
                    else
                        _window.FocusOrShow();
                });
                // The generator lives beside the browser because publishing a pack and browsing one are the
                // two halves of the same job, and a user who has just installed a pack is the one most likely
                // to want to publish their own.
                _menuGeneratorButton = menu.AddButton(GeneratorMenuLabel, ShowGeneratorWindow);
            }
            catch (Exception e)
            {
                FlaxEngine.Debug.LogWarning($"FlaxAssetManager: Failed to add Plugins menu entry: {e.Message}");
            }
        }

        /// <summary>
        /// Removes the menu entries this plugin added: its buttons (by text - a script hot-reload
        /// drops the reference, so text is the only handle).
        /// </summary>
        private void DisposeMenuEntries(ContextMenu menu)
        {
            // Both of this plugin's buttons, found by text: a script hot-reload drops the field, and a
            // second reload would then add a second copy of each entry.
            foreach (var b in menu.Items.OfType<ContextMenuButton>()
                         .Where(b => b.Text == MenuLabel || b.Text == GeneratorMenuLabel).ToArray())
            {
                try { b.Dispose(); } catch { }
            }
            if (_menuButton != null)
            {
                try { _menuButton.Dispose(); } catch { }
                _menuButton = null;
            }
            if (_menuGeneratorButton != null)
            {
                try { _menuGeneratorButton.Dispose(); } catch { }
                _menuGeneratorButton = null;
            }
        }

        public override void DeinitializeEditor()
        {
            // DisposeMenuEntries finds the button by text, so it cleans up even when the
            // reference was lost to a script hot-reload. The top-level Plugins button itself is
            // left in place: it belongs to the menu bar, not to this plugin's lifetime.
            try
            {
                var menu = Editor?.UI?.MainMenu?.GetButton(PluginsMenuLabel)?.ContextMenu;
                if (menu != null)
                {
                    DisposeMenuEntries(menu);
                }
            }
            catch { }

            Editor.InitializationEnd -= OnEditorInitEnd;

            if (_window != null)
            {
                try
                {
                    // HideOnClose=true so Close() just hides; Dispose fully removes from MasterPanel.
                    _window.Close();
                    _window.Dispose();
                }
                catch { }
                _window = null;
            }
            if (_generatorWindow != null)
            {
                try
                {
                    _generatorWindow.Close();
                    _generatorWindow.Dispose();
                }
                catch { }
                _generatorWindow = null;
            }

            Installer?.Dispose();
            Installer = null;
            SourceManager?.Dispose();
            SourceManager = null;
            Instance = null;
            base.DeinitializeEditor();
        }

        /// <summary>
        /// Show the manager window on demand (e.g. from menu).
        /// </summary>
        public void ShowWindow()
        {
            _window?.FocusOrShow();
        }
        /// <summary>
        /// Show the manifest generator, creating it the first time it is asked for. Created on demand and
        /// not up front like the browser window: the generator holds its own HTTP client, and a scan is a
        /// deliberate act, so a session that never opens it should not have paid anything for it.
        /// </summary>
        public void ShowGeneratorWindow()
        {
            try
            {
                if (_generatorWindow == null)
                {
                    _generatorWindow = new ManifestGeneratorWindow(Editor, Settings, SourceManager);
                    // Same hide-don't-destroy arrangement as the browser window, so closing the window and
                    // reopening it does not lose the last scan.
                    _generatorWindow.Hide();
                }

                if (_generatorWindow.IsHidden)
                    _generatorWindow.Show();
                else
                    _generatorWindow.FocusOrShow();
            }
            catch (Exception e)
            {
                FlaxEngine.Debug.LogError($"FlaxAssetManager: the manifest generator window could not be opened: {e.Message}");
            }
        }
    }
}
