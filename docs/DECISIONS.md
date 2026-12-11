# Open decisions — FlaxAssetManager

Decisions the code cannot make for itself. Each entry: the situation, the options, my
recommendation, and the blast radius. Numbered so they can be referenced from commits/issues.
Items already resolved without needing a judgement call are in `AGENTS.md` →
"Fixed" (and the changelog of the commit that lands them).

---

## D1 — Material creation lives in the plugin, not the engine · **resolved**

The plugin owns the whole feature: `Core/Utils/MaterialGraphBuilder.cs` creates the asset with
`Editor.CreateAsset("Material", path)` (the engine's own content-browser creator) and builds the PBR
surface graph through the public editor Visject API. A stock 1.13
`Binaries/Editor/Linux/Development/FlaxEngine.CSharp.dll` exposes `Editor.CreateAsset(string,string)`
and nothing that creates a material with its textures already connected, so the wiring lives this
side. Verified by compiling the editor module against that assembly from an official release.

**The guardrail:** every engine symbol this plugin calls must exist in the Flax 1.13 *release*
sources — the `compat/` CI build against the official editor assembly (`-warnaserror`) enforces it.
This document names no engine symbol that is absent from a release, on purpose: naming them has
twice led code back to them.

Implemented in plugin code (it is material *policy*):

- texture nodes → root boxes `Color 1 / Emissive 3 / Metalness 4 / Roughness 6 / AO 7 / Normal 8 /
  Opacity 9 / PositionOffset 11` (Height), plus `Normal Map (5,4)` for the normal map — it samples +
  decodes its own texture, so its decoded X,Y go `Unpack Float4` → `Pack Float2` → × `NormalStrength`
  → `Derive Normal Z` → Normal;
- public parameters `Color` (white), `EmissiveColor` (black = no emission; drives the Emissive input
  directly when the pack ships no emissive map) and `NormalStrength` (1; scales the normal's
  tangent-space XY before Z is re-derived);
- the created asset id, read back with `Content.GetAssetInfo` instead of a native out-param.

Consequences: material creation is enabled from the pack's `MaterialTextures` again (the
force-disable in `FlaxAssetManagerWindow` is gone — today it runs inside the one **Install** action
for such a pack), and every engine call in the material pipeline
is marshalled to the editor main thread — the D3 pattern, applied here first because a Visject
surface is editor GUI state, not a background-safe API.

Unchanged residual risk: the hard-coded Visject group/type ids and box indices are
engine-version-sensitive — they moved from the importer into `MaterialGraphBuilder.cs`.

---

## D2 — Licensing (plugin + vendored UI kit + catalog) · **resolved**

**Decided:** MIT, `Copyright (c) 2026 envision3d`, for everything this side of the assets.

* Plugin: `LICENSE` (MIT) added; `FlaxAssetManager.flaxproj` now carries `Company`, `Copyright`,
  `MinEngineVersion: 1.13.7012`; the plugin description fills `Author` / `AuthorUrl` /
  `HomepageUrl` / `RepositoryUrl` (the editor's Plugins window shows these).
* `EKEditorUIKit/` is the author's own code — the kit's sources carry **no** third-party copyright
  headers (verified file by file), so it is licensed under the same MIT license. `EKEditorUIKit/README.md`
  states the license, the vendoring mechanism, and the intent to possibly extract it into a standalone
  UI library later. No separate license file is needed inside the kit because nothing is being
  redistributed from someone else.
* The **catalog** (manifests for third-party sources, plus the scraper) lives in a separate
  repository that stays private and is **not referenced from this plugin repository** at all — no code,
  no README, no docs. The plugin ships only `docs/example_manifest.json` and documents authoring and
  hosting your own manifests (README → "Authoring and hosting your own manifests"). The catalog is MIT
  with an explicit **asset carve-out**: manifests link to assets, they never ship them, so each source
  keeps its own license and the obligations land on the **end user** who ships them — CC-BY-3.0 /
  CC-BY-4.0 (attribution in the shipped project), Apache-2.0 (keep license/NOTICE + credit), MIT (keep
  the notice). The plugin README states those families **in this repository**, so users are not sent
  elsewhere to learn their duties.
* Identity: `Author` / `AuthorUrl` / `HomepageUrl` / `RepositoryUrl`, both `.flaxproj` `Company` /
  `Copyright` fields, and the README point at `envision3d` / `github.com/envision3d/FlaxAssetManager`.

**Remaining:** create the public GitHub repository for the plugin and commit. The catalog repository
stays **private** and keeps zero references from this plugin. Two follow-up tickets: a "copy credit
line" action in the detail panel (built from the manifest's `license` + `author`/`credit` fields),
which turns the CC-BY/Apache attribution duty into a one-click for users; and the `sourceId`
namespace question — ids built from a third party's own reverse-DNS domain are not ours to claim and
are permanent per the spec, so a catalog-owned prefix (`net.<owner>.catalog.*`) is cheaper to adopt now
than later (see D12).

---

## D3 — GUI mutation after `await` happened off the main thread · **resolved**

The engine installs **no `SynchronizationContext`** (verified: no `SynchronizationContext` anywhere
in `Source/Engine`), so every `await` continuation resumes on a thread-pool thread. Six
`async void` handlers in the window used to touch GUI controls, engine assets and settings files
after resuming:

`RefreshSourcesAsync:726`, `LoadPreviewImagesAsync:1430`, `OnInstallClicked:1641`,
`OnInstallMaterialClicked:1700`, `OnPreviewClicked:1801`, `OnRemoveClicked:2067`
(plus `ImageView`, fixed earlier by routing its texture decode through `Scripting.RunOnUpdate`).

Symptoms to expect: rare GUI glitches/deadlocks on install completion, preview leaks, and
engine "not on main thread" assertions — all inherently flaky, so they surface as "sometimes
breaks".

**Decided: option (2) — one dispatcher, and one hop per flow.**

* `Core/Utils/MainThreadDispatcher.cs` wraps `Scripting.RunOnUpdate`, the hop the engine's own
  scripting updates use. Convention: **I/O on the pool, then hop once and do all engine/GUI work
  inside one lambda.**
* Every handler above now ends in a single `await MainThreadDispatcher.RunOnMain(...)` tail —
  `FlaxAssetManagerWindow.cs:1543`, `1678`, `1743`, `2111`, and `1869` / `1933` / `1944` / `1965`
  for the preview. The preview hops in stages because the content refresh, the asset-registry lookup
  behind `Content.LoadAsync` and the preview scene graph are all main-thread APIs, while
  `AudioClip.WaitForLoaded` (blocking) deliberately stays off the main thread.
* Fire-and-forget reports cannot use that hop: there is nothing to `await`, and `Progress<T>`
  captures the (absent) context, so it resumes on the pool. The installer's `Progress`/`Log` events
  are queued into a `ConcurrentQueue<Action>` drained by the first line of `OnUpdate` (`758` →
  `DrainMainThreadCalls`, bounded at 64 per frame so a long install cannot starve the editor), and
  `WindowProgress:830` replaces every `Progress<T>` the window used to build.
* Queued updates are dropped once `IsDisposing` is set, and every marshalled tail re-checks it, so a
  late report cannot touch controls that are being disposed.
* `MaterialCreatorService` already marshalled through a private `RunOnMain`; it now delegates to the
  shared helper (`MaterialCreatorService.cs:201`), so the plugin has one convention.
* `RefreshSourcesAsync` keeps its pre-existing pattern (`Interlocked` flags → `OnFetchedMainThread`
  from `OnUpdate`) — the same idea, already main-thread safe.

**Remaining:** a QA pass on an editor build. GUI threading cannot be exercised headless, so the
behaviour to check by hand: install a pack, install + create material, preview audio while switching
packs/sources, remove a pack, and close the window mid-install. `FLAX_AM_E2E=1` (`VariantE2ETest`)
drives install and material creation inside the editor as the regression harness.

---

## D4 — E2E test ships inside the release assembly · **resolved (runtime gate accepted)**

`Core/Tests/VariantE2ETest.cs` is compiled into the editor module. Two changes made it safe to keep:

* It is now **source-agnostic**: it fetches whatever sources the user has configured, picks the first
  pack offering at least two variants, and derives every expectation from that manifest - variant ids,
  file sets, variant display names, the `SelectedVariants` key. No source id, pack id, variant id,
  filename, host or pack count appears in the file, so an upstream manifest change cannot make it wrong
  and adding a source never requires editing the test. If no fetched pack offers two variants, the
  variant checks report as skipped, not failed.
* The gate stays at **runtime** (`FLAX_AM_E2E=1`). A compile-time gate was attempted and is verified
  **unavailable for plugin modules on stock 1.13**: `Module.Setup` -> `options.ScriptingAPI.Defines`
  does not reach a plugin's C# assembly (a deliberate compile error inside `#if FLAXAM_E2E` was not
  reported by the builder), and `Target.GlobalDefinitions` only feeds native
  `CompileEnv.PreprocessorDefinitions`. Shipping a build symbol that no supported path can define
  would be worse than an honest runtime gate.

It remains the only automated end-to-end check: ~300 lines, one entry point, inert without the env
var. If Flax later adds a C# define path for plugin modules, wrapping the file in `#if` is a one-liner.

---

## D5 — Material role coverage · **warning implemented, coverage open**

`MaterialRoleDetector` maps BaseColor / Normal / Metallic / Roughness / AO / Emissive / Height /
Opacity (+ combined ARM). No patterns for **gloss/specular, cavity, curvature, ID/zone maps** —
those files get role `None` and are silently skipped by the material builder.

Decide: (a) leave as is and surface a UI warning "N textures not used by the material"; (b) add
gloss→Roughness (with the 1−x caveat, which needs a `1 - x` node in the graph); (c) add cavity→AO
multiply. Recommendation: (a) now (cheap, honest), (b)/(c) only if real packs need it.

**Implemented (a).** The details panel states it: `FlaxAssetManagerWindow.CountUnusedMaterialTextures`
counts the pack's `MaterialTextures` whose role detects as `None` at the selected variant, and
`SelectPack` appends "N texture(s) unused by the material (gloss/specular/cavity/curvature/ID maps
are not wired)" to the status line, in the same accent colour as the "installs code" affordance. The
number is recomputed per variant, because a variant can be the thing that carries the gloss map.

Why a warning and not a silent skip: the material looks complete. A user who installed a 9-file
PBR set and sees baseColor/normal/roughness/metallic wired has no way to learn that the
gloss, AO-in-Cavity, curvature and ID maps went nowhere, and will conclude the importer is broken
when the render does not match the source's own viewer. Stating the limit is the cheap, honest fix.

(b)/(c) stay open. Both need a graph node with an argument (a `1 - x` invert for gloss, a multiply
for cavity), and a gloss→roughness conversion is only correct for materials authored as gloss —
getting that wrong is worse than not doing it, because the render changes subtly and the user has
no signal. The trigger for implementing them should be a real pack where it matters, not symmetry
of the enum.

---

## D6 — Uninstall completeness · **resolved (a)**

Uninstall deletes the recorded downloaded files, prunes folders that become empty (pack root kept
while non-empty), strips the `.flaxproj` reference for plugin packs, and removes the record. It
**does not** delete the generated material (`M_<packId>.flax`) nor the `.flax` assets produced by
importing model sources — so an "uninstall" leaves visible assets in the Content tree.

Decide: (a) record generated/imported asset ids at install time and delete them (+ their sidecar
folders) on uninstall; (b) keep as is and state it in the UI ("leaves imported assets") — README
currently states it. Recommendation: (a) — users will judge "uninstall" by what is left behind.

**Implemented (a).** An install record now carries the assets the install *produced*, and uninstall
deletes them:

* `InstalledEntry.GeneratedAssets` (JSON `generatedAssets`) lists project-relative `.flax` assets.
  `AssetInstallerService.ImportModelsAsync` returns exactly the `.flax` files the import pipeline
  wrote (diffed against a pre-import snapshot of the pack root, `NewFlaxAssets`), so a partial
  import records what actually landed. `MaterialCreatorService` appends the generated
  `M_<packId>.flax` through `RecordGeneratedAsset`.
* `AssetInstallerService.DeleteGeneratedAssetsAsync` runs at the end of uninstall: recorded assets,
  then the derived sidecars of every downloaded file the editor imports
  (`AssetInstallerService.ImportedSourceExts`: a recorded `Rock.tga` also deletes `Rock.tga.flax`
  and the `Rock.tga/` derived-data folder). Deriving sidecars matters for installs made before the
  field existed, so an upgrade does not leave the old packs un-cleanable.
* `TryDeleteEmptyPackFolder` removes the pack folder when nothing is left in it, so a removed pack
  does not leave an empty shell in the Content browser. A pack root that still holds files the
  record does not name is left alone.

Constraints kept from the existing safety rules: every delete goes through
`GitSafety.IsUnderRoot(…, Globals.ProjectFolder)` like the `files` loop, a locked or in-use asset
logs a warning and continues rather than aborting the uninstall (the record is removed after, so
the user is told what stayed behind instead of being shown a fake success), and closing the window
cancels the deletes via the shared install token (L7).

---

## D7 — Plugin packaging metadata · **mostly resolved**

`FlaxAssetManager.flaxproj` now sets `Company`, `Copyright` and `MinEngineVersion: 1.13.7012`, and
`FlaxAssetManager.cs:17-20` fills `Author` / `AuthorUrl` / `HomepageUrl` / `RepositoryUrl` — that is
what the editor's Plugins window renders (double-click a plugin's author label to open its URL).
`MinEngineVersion` on a **plugin** is advisory: `Flax.Build` never enforces it, and the editor's fatal
version check (`Editor.cpp:636`) applies to the project you open, not to plugin references.

**Icon: not shipped, by owner decision** (the Plugins window falls back to its default icon; the
convention, if that ever changes, is a square texture at `Content/FlaxAssetManager.Icon.flax`, 128–256
px, inside the plugin directory). The release version is **1.0.0** in both `.flaxproj` files (`PluginInfo`
has no version field), so what remains is tagging `v1.0.0` at the first public commit, so "which version
am I on?" has an answer.

---

## D8 — Publishing hygiene · **complete; publication state open**

No `SECURITY.md` — the owner decided a general caution is enough. The README's *Usage* opens with
**"Only add manifest URLs you trust"**, and D12 documents the trust model, the implemented guards
(https-only git URLs, ref validation, per-argument spawn, path containment, streamed size cap, optional
`sha256`) and the **"installs code"** confirmation gate in the window. Reporting is an ordinary GitHub
issue; *private vulnerability reporting* is deliberately **not** enabled.

**Now present:** `CHANGELOG.md`, `CONTRIBUTING.md`, and CI. `.github/workflows/compat.yml` builds **both**
targets exactly as `AGENTS.md` documents, from a **stock** engine at the supported version (D1 resolved)
— the check that the plugin has not drifted back onto patched engine API — with `compat/` as the
reference-only project it builds.

**Also now present:** `.gitattributes` (LF in the index, binaries never normalised or diffed) and
`.github/ISSUE_TEMPLATE/` bug + manifest/pack forms and a PR template that lists the real gates
(compat build, material E2E, window-close, docs in the same commit).

**Now present:** `.editorconfig` (LF, 4-space C#, 2-space data files, vendored kit and binaries
excluded — it records what the tree already is, so it is drift protection, not a reformat request),
`.github/CODEOWNERS` (marks the vendored kit and the install/material paths; the GitHub address is a
placeholder until the repo exists), and `.github/dependabot.yml` (monthly `github-actions` updates
only — the engine pin is deliberately **not** automated, because the compat build tests a specific
supported version, and the plugin declares no NuGet ranges of its own).

**Still missing:** nothing on the original list. What remains is publication state (no repo, no
commit, no tag), so these files have never been exercised by GitHub.

---

## D9 — PRD rewrite scope · **resolved (shrink)**

`PRD.md` (Sep 20) was materially stale: file map, enum lists, *future work* that is implemented,
no material/preview/test coverage, dev-loop commands pointing at the pre-split layout
(details in `AGENTS.md` → doc status).

Decide: full rewrite (~half a day) vs. shrinking it to product intent + "implementation truth =
`docs/MANIFEST_SPEC.md` + `AGENTS.md`". Recommendation: shrink — one source of truth for the
implementation, PRD keeps goals/use-cases/decisions.

**Implemented (shrink).** `PRD.md` is product intent only now: what the plugin is for, goals,
non-goals, use-cases, the product-level rules the implementation is built around (each pointing at
its decision record), and success criteria. The schema, file map, enum lists, install-flow sections,
build commands and the *future work* list are gone, and the header says plainly that
`docs/MANIFEST_SPEC.md` and `AGENTS.md` win on any conflict.

Why shrink rather than rewrite: the stale sections were not badly written, they were **duplicates**.
The file map rotted when the code moved, the enum list rotted when `MaterialTextures` arrived, the
future-work list rotted as previews and variants landed. A full rewrite would have produced a
fresher copy of the same facts — the same decay with a later start date. `AGENTS.md` (doc-status
note, file map, pointers) and the README links now describe that split instead of flagging
staleness, and a rule stated once cannot be contradicted by its own second copy.

---

## D10 — UI ownership · **vendoring settled (keep vendored)**

The window is ~2,340 lines of pixel-positioned layout on top of the vendored `EKEditorUIKit` (564 lines; ~7,830 lines of C# in the plugin).
Decide whether to keep the vendored kit (upstream it as its own plugin? contribute to Flax's own
UI?), and whether to restructure the window into `Controls/` with anchored layout. Recommendation:
defer the layout refactor, but settle the vendoring/licensing question now (part of D2) because it
affects redistribution.
**Vendoring settled: keep it vendored, MIT, same author, no upstreaming planned.** The licensing
side is already closed by D2 — `EKEditorUIKit/README.md` states MIT, Copyright (c) 2026 envision3d,
same holder as the plugin, so redistribution inside the plugin folder is unremarkable: one license
covers the tree, and the kit is referenced with `$(ProjectPath)` so a clone is self-contained.

The decision recorded here is what *not* to do: not a separate plugin package (a second repo, second
version, and `MinEngineVersion` to keep in lockstep for one consumer), not a PR to Flax's own editor
UI (Flax's editor GUI is a low-level surface with its own release cadence; the kit is a small set of
app-shaped widgets — `FlatButton`, `ListRow`, `KeyValueRow`, `StatusBar`, `Theme` — tuned to this
window). Marked in `.github/CODEOWNERS` so the vendored folder is visibly not ordinary plugin code.

Trigger to revisit: a second consumer appears, or someone else wants the widgets. Until then the kit
has no API-stability promise, which is what the vendoring buys and `EKEditorUIKit/README.md` already
says. The **layout refactor** (window into `Controls/`, anchored instead of pixel-positioned) stays
deferred — it is a large, purely internal diff with no behaviour change to verify against, and the
manual QA list is what protects this plugin, not the compiler.

---

## D11 — Network behaviour · **manifest retry/ETag implemented; pack-download retry open**

Originally: no retry/backoff, no ETag/`If-None-Match` caching, `sha256` optional (so most community packs
install unverified), and the download size cap is a compile-time constant
(`AssetInstallerService.MaxDownloadBytes = 2 GiB`).

Size is now bounded on every read path, not just pack files: `MaxDownloadBytes = 2 GiB` per pack file
(streamed), 8 MiB per manifest, 16 MiB per index/linked manifest, 64 MiB per preview image or audio file
(`HttpStream`). What remains open is the *policy* questions below, not the unbounded-read risk.

Decide: (a) add retry-with-backoff + ETag for manifest fetches (cheap, high value for
`Refresh`); (b) require `sha256` for `assetPack` in the catalog repo (author-side policy, plugin
stays tolerant); (c) expose the size cap in `Settings.json` (per-project policy).
Recommendation: (a) + (b) yes, (c) only if anyone hits the limit.

**Implemented (a) for manifest reads.** `HttpStream` owns the polite path now: a GET goes through
`SendWithRetryAsync`, which retries **408 / 425 / 429 / 5xx**, transport failures, and a timeout the
caller did not request, up to `MaxAttempts = 3`, with exponential backoff from `BaseRetryDelay`
(400 ms) plus jitter, honouring a server `Retry-After` capped at `MaxRetryDelay` (10 s — sleeping
minutes on one source is worse than one extra request). A 404, a 403, or an oversize response is
**not** retried: those are facts about the source, and Refresh fans out over every source, so
retrying them turns a broken experience into a slow one.

`FetchTextAsync` adds conditional GET. `AssetSourceManager` keeps a per-URL `CachedManifest` (the
validator and the body it came with, in memory, behind a lock); a 304 reuses the cached text, and
that status is handled *before* `EnsureSuccessStatusCode`, which would treat it as a failure. The
cache is dropped when the source list changes — add, rename, remove, add-linked-source all call
`FetchAllAsync(force: true)` — so an edit is always a full read, and the Refresh tooltip states the
304 behaviour.

**Weak validators are the normal case, not the edge case.** nginx, Apache and the CDNs answer a
static file with `W/"..."`; that is what `Headers.ETag.ToString()` renders and therefore what gets
cached, and the `EntityTagHeaderValue` **ctor** takes the quoted tag plus a separate `isWeak` flag,
so handing it that rendered header throws `FormatException` ("The format of value 'W/"…"' is
invalid."). Every source then fetched cleanly once per editor session and turned red on every
**Refresh** after that — the error surfaced as a per-source `FetchedSource.Error`, not as a cache
miss. `SendWithRetryAsync` parses with `EntityTagHeaderValue.TryParse` (it understands the `W/`
prefix) and falls back to `TryAddWithoutValidation`, so the validator goes back to the host verbatim.
Weak matching ignores the indicator (RFC 9110 §8.8.3.2) and nginx answers a 304 with the strong form
of the same tag, so a strong/weak ping-pong costs nothing.

**Not done, on purpose: pack file downloads do not retry.** An install writes 6 files in parallel
into the project with rollback; a retry loop there needs partial-failure semantics the E2E and the
manual QA list cannot exercise today, and re-downloading a 2 GiB file behind a rate limiter is not
obviously kinder than failing cleanly. That is the rest of (a), and it should land with a test for
the resume/rollback path.

(b) stays a catalog-side policy: the plugin verifies `sha256` when present and installs unverified
when absent — a published catalog should require it. (c) stays undone: the caps are compile-time
(2 GiB per pack file, 16 MiB index, 8 MiB single manifest, 64 MiB preview) and nobody has reported
hitting one.

---

## D12 — Trust model of a manifest source · **plugin side implemented; catalog policy answered**

A manifest is remote input: it is fetched over HTTPS, and its entries become files on the user's disk
(`files[]` downloads, `archivePack` zip extraction, `pluginProject` **git clones of third-party
repos**). The plugin's guards are mechanical — https-only git URLs, validated branch/commit names, per-
argument git invocation, path containment on every write and delete, streamed size cap, optional
`sha256` — none of them judge *intent*. So the policy question is about **which sources you point
users at**, not about parsing:

* Which sources are advertised, and who reviewed them before being added?
* Are `pluginProject` entries (arbitrary git clones) allowed in catalogs you distribute at all?
* Does `sha256` become mandatory for any source you publish, and is it published by the source or
  transcribed by the catalog author?
* What the README tells users to expect when they add a third-party URL.

Recommendation: an allowlist with a review step per source (and per `pluginProject`), `sha256`
required for catalogs you publish yourself, and an explicit statement that a catalog is a
convenience index — not an endorsement and not a security boundary. The plugin README already says a
manifest URL means trusting its host; keep the rest of that policy wherever catalogs live (today:
outside this repository, see D2).

**Implemented in the plugin (the visible part of the policy):** the details panel shows the selected pack's
source **host** (`From`) and license; a pack with `Script` files, or a `pluginProject`, shows
**Installs code: …** in the status line and requires an explicit confirmation naming host, destination and
files, before anything is written (`PackInstallsCode` / `ConfirmCodeInstall` in the window). The rest stays
an author decision: which sources get advertised, whether `pluginProject` entries appear in a catalog, and
whether `sha256` is mandatory there.

**The four policy questions, answered at the level this repository can answer.** The catalog itself
lives outside this repo (D2), so the answers are stated as the plugin's published defaults — the
behaviour a user or a catalog author can rely on, and what the plugin refuses to imply:

* *Which sources are advertised?* **None, from here.** The plugin ships no catalog, no index, no
  default URL, and the README's first usage line is "only add manifest URLs you trust". The
  `.github/ISSUE_TEMPLATE/manifest_and_pack.yml` form is where a source being *proposed* for a
  catalog gets reviewed by hand, field by field (`sourceId`, host, license, `sha256` presence).
* *Are `pluginProject` entries allowed in a distributed catalog?* **Allowed, and gated.** The plugin
  cannot bless them, so it makes the decision visible instead: the details panel says
  **Installs code: …** with the host, and the install asks before cloning. A catalog that lists one
  has taken on the review of that repo; the PR template lists the code-install path as a gate.
* *Is `sha256` mandatory?* **Recommended and default for published catalogs** — required for
  `assetPack` entries a catalog author publishes, verified when present, installed unverified when
  absent. The plugin stays tolerant (community manifests exist without hashes) and says so in
  `docs/MANIFEST_SPEC.md`; a catalog's own README should state which of its entries are hashed.
* *What users are told to expect when adding a third-party URL:* the README's trust section — the
  host is trusted entirely (its files, its paths, its text, its links), installs are contained to
  the project, code-installing packs are confirmed, and `sha256` is the only integrity signal a
  manifest can carry.

---

## D13 — Index manifests (a master manifest that links other manifests) · **implemented**

Goal: publish **one URL** whose contents the owner controls, so users add a single source and pick from a
list the owner keeps updating — without the plugin shipping a catalog (D2) or advertising sources (D12).

Shape: `manifestKind: "index"` + `entries[]` (`sourceId`, `sourceName`, `url`, `description?`, `tags?`).
Rejected alternatives: a `linkedSources[]` field on a *pack* manifest (one file then means two things, and
"reject the whole manifest at the first violation" gets muddy when the rules differ per section); and
`includes[]` **merge** semantics (a merged view would surface content from URLs the user never reviewed and
would blur the per-source install-record key).

Decisions baked in:

* **An index links, it never installs.** No assets, no records, no automatic following. Each entry becomes a
  source through one explicit click, and the linked manifest is validated as an ordinary manifest. Trust
  stays a per-URL decision (D12) instead of transitive.
* **`sourceId` is the join key.** Entry ids must be unique inside an index and must not collide with an
  already-configured source: `ValidateIndex` enforces the first, `OnAddLinkedSourceClicked` the second,
  because `sourceId` keys `.installed.json` and a collision would silently merge two sources' records.
* **`assets` is no longer `Required.Always` in the model** (an index has none). Enforcement moved into
  `ValidateManifest`, which still rejects a pack manifest without `assets`. Validation is the single
  authority — do not reintroduce JSON-level `Required` for fields whose rules depend on the manifest kind.
* UI: index rows in the asset list (`RebuildIndexList`), an index-specific details panel
  (`SelectIndexEntry`) and **Add linked source** (`OnAddLinkedSourceClicked`); pack actions hide while an
  index is selected, and arrow-key navigation follows whichever list is showing (`_listIsIndex`). The add
  itself reports in the status bar (`_pendingSourceNote`), like **Add URL** does, not in a modal.

Deliberately not done: searching across linked manifests, "add all entries", and any weighting of entries
hosted on the index's own domain. Each buys convenience at the cost of trust-parsing the index does not need.


---

## D14 — Writing to disk from remote input: clone-to-staging, and archives cannot deliver code · **resolved**

D12 settled *which* sources to trust; the plugin's own job is that a manifest never destroys something it
did not create. Two flows write outside their own record, and both were fixed the same way — **validate
first, write to a staging location, publish on success**.

**`pluginProject` install (`AssetInstallerService.InstallPluginProjectAsync:334`).** The old flow derived a
folder name from the manifest's git URL, deleted `Plugins/<that name>` **before** validating the URL, ref
and commit, then cloned into it. Consequences: an unreachable URL, a rejected ref/commit or a repo with no
root `.flaxproj` left the project with a folder deleted; a URL basename could name the manager's own
folder, deleting the code that was running the install; and `Plugins/Flax` (the editor's own plugin tree)
was reachable by a manifest whose basename was `Flax`.

Now, in order:

* URL scheme, ref and commit are validated **before** the filesystem is touched (as is every git
  invocation: argument list + `--` end-of-options, so no manifest field becomes a git option).
* The folder derived from the URL must resolve to a **direct child of `Plugins/`** and must not contain
  the folder this plugin's own assembly runs from.
* An existing `Plugins/<name>` is replaced **only** when a recorded `pluginProject` install of this
  manager owns it (matched on the resolved path). Anything else — a plugin the user cloned by hand, the
  editor's own plugins — is refused with a message naming the folder, and nothing is changed.
  validated there (root `.flaxproj` present, HEAD resolved). Only then does the swap run, as **two
  renames**: the owned tree is moved aside to `Plugins/.flaxam-replaced-<guid>` and the clone is moved in,
  and the replaced tree is deleted once the install succeeded. If the move-in fails, the old tree is renamed
  back — a failed swap costs nothing. The `finally` removes any leftover staging folder.

**`archivePack` extraction (`AssetInstallerService.InstallArchivePackAsync`,
`AssetSourceManager.CheckArchiveEntryName:380`).** Archive entries carry no manifest `type`, so the
per-file extension whitelist never applied to them, and `PackInstallsCode` reports an archive as
not-installing-code — so an archive could drop `Startup.cs` into the content tree with no confirmation
and no record of its intent. Every entry name is now checked **before anything is extracted**:

* **Reject** (whole install fails, files rolled back): a C# script, an executable, a native library or an
  interpreter script (`.cs`, `.dll`, `.exe`, `.so`, `.dylib`, `.sh`, `.ps1`, `.py`, `.js`, `.lua`, …). An
  archive always extracts into the content destination, so this is the only code route left, and it is
  closed — plugin code goes through `pluginProject`, which the window gates with a confirmation.
* **Skip** (entry dropped, install continues): docs, C++ sources, JSON, loose data, VCS metadata. They are
  forbidden as *installed assets*, and upstream archives carry them routinely (a zip of a repo has its own
  `README.md`), so failing a pack over them would be user-hostile.
* **Extract**: everything else, including extension-less names (`LICENSE`, `README`).

The `assetPack` rules (`ValidateFiles`) are deliberately **unchanged**: a pack author controls those
paths, and real packs that pass today keep passing.
**The read side of the same rule.** The write paths are contained, so the OS-integration paths may not
be the loose ones — their input is also data on disk:

* `SystemFileOpener.TryOpenInEditor` opens only files inside `Globals.ProjectFolder` (`GitSafety.IsUnderRoot`)
  and refuses extensions a shell would *run* (`.exe`, `.lnk`, `.reg`, `.url`, `.ps1`, …). Windows opens by
  shell execute, so "open in the editor" for an attacker-chosen path is code execution; the caller today is
  the **Edit source list** button, whose path comes from `Settings.json`.
* The website button calls `Platform.OpenUrl` only for `http(s)`. `Platform.CanOpenUrl` asks the OS whether
  *any* handler exists, so a manifest `file://`, `mailto:` or custom-scheme link would otherwise open a file
  manager, a mail composer or an installed app.
* `SettingsService.IsValidDestination` refuses drive hints, drive roots, UNC shares and traversal, so a
  hand-edited `contentDestination` cannot turn an installed path into an absolute one elsewhere.

**Material graph ids.** The box ids `MaterialGraphBuilder` wires into (`Color 1`, `Normal 8`, …) are
engine-internal (`MaterialNodeBoxes` is not public), so CI proves they compile, not that they still name
the same socket. `ValidateRootInputBoxes` checks each one against the engine's live box metadata (present,
is an input, expected value type) before wiring and refuses to build the graph on a mismatch — a silent
mis-wired material becomes a loud, actionable log line.

**Remaining:** manual QA of both flows in an editor build — install a plugin pack twice (replace path),
install one whose URL basename is `FlaxAssetManager` (refused), point one at a nonexistent repo (existing
tree intact), and install an archive containing `README.md` plus a `.cs` (the `.cs` fails it, cleanly).

---

## D15 — One install action, not two · **resolved**

The details panel used to offer **Download** (files, model import) and **Install** (files **+** a
generated PBR material) as two buttons for a texture pack, plus **Remove**. Users asked what the
difference was, which is the sign the split was the author's, not the user's.

**Resolved: one action.** `_installButton` is labelled **Install** / **Update** / **Reinstall** from
the install record and, for an asset pack whose textures have detectable PBR roles, the same click
also builds the material; every other pack type installs as before. `_installMaterialButton` is
gone, along with the second enabled-state rule it needed. **Remove** is visible only while the
record says something is installed. `RefreshActionButtons` is the single place that computes label,
enabled state and tooltip — from the **record**, not from the pack type — so model, script, audio,
archive and plugin packs get identical behaviour, and both buttons go disabled while an operation is
in flight (one install per window; the second click cannot start a concurrent one).

Why collapsing rather than renaming: a texture pack without its material is a folder of images, and
"download" promised something a user would then have to finish by hand. The decision is derivable
from the pack (`HasMaterialTextures`), so the pack makes it; the tooltip and the D5 unused-texture
line tell the user what is about to happen. Keeping two buttons would have kept a state where
"installed" meant two different things for one pack — which is what made **Remove** ambiguous.

`withMaterial` is computed in `OnInstallClicked` and drives both the flow and its own token
(`_installMaterialCts`, cancelled on close like every other operation), so the tooltip's promise and
the click's behaviour are computed from the same predicate.

---

## D16 — Self-update: `git pull` in the plugin folder, then a scripts recompile · **resolved**

The plugin installs plugin projects by cloning them, and it is itself a git checkout — for a user who
installed it the same way, and for a contributor. Updating it meant leaving the editor: find the folder,
`git pull`, rebuild. The last step is the one users miss, because `Binaries/` is generated by Flax and is
not in git, so a freshly pulled tree is invisible until the scripts are rebuilt and reloaded.

**Resolved: an Update Plugin header button** (far right of the source bar in `FlaxAssetManagerWindow`)
driving `Core/Services/PluginUpdateService.cs`:

* **`git pull --ff-only` in the plugin's own folder.** The folder is **discovered by its project file, never
  guessed from a folder name** (`Core/Utils/FlaxProjectLocator.cs`): a plugin identifies itself with its
  `.flaxproj` — the file name, or the `Name` inside it — while the folder is whatever a git URL, an archive,
  a fork, or the user chose. Routes, in priority order: the project folder that built the running assembly
  (walking up from `Assembly.Location`, since the `Binaries/<target>/<platform>/<arch>/<config>` depth is the
  builder's business, not ours), the `.flaxproj` the **open project references** (the tree's own record of
  where its plugins live, written when the plugin was added), the folder this plugin's `.installed.json`
  records for a `pluginProject` install (named from the git URL), a bounded shallowest-first scan of
  `Plugins/`, the documented `Plugins/FlaxAssetManager`, and last the project folder the assembly was built
  into, which is the only route that finds a fork that renamed the project file too. Every candidate has to
  *be* this plugin's project folder, and the result must sit inside `Globals.ProjectFolder`: this is a write
  path, so it takes the containment rule of D14. A project file at the top of the open project is the host
  project (project targets build into it) and is skipped, so it is never mistaken for the plugin.
  The old code assumed the folder name, and a plugin installed into a folder named after its git URL — which
  is what the installer creates — failed with "`FlaxAssetManager.flaxproj` not found".
* **Preflight refuses, and nothing is written.** Not a git checkout, a dirty work tree
  (`status --porcelain`), a detached HEAD (`symbolic-ref -q HEAD` exits 1) and a branch with no upstream
  (`rev-parse --abbrev-ref @{u}` exits 128) are each reported with the thing to fix. `--ff-only` is the
  last of that family: the button means "take what upstream published", not "reconcile my branch with
  it", so a diverged checkout exits non-zero with git's own advice and leaves the user's commits alone.
* **The recompile is a request, not a handover.** `ScriptsBuilder.MarkWorkspaceDirty()` +
  `ScriptsBuilder.Compile()` (public stock API on 1.13, so the `compat/` probe compiles it) run on the
  main thread through `MainThreadDispatcher`, and only when HEAD actually moved: a scripts compile
  reloads the plugin's assemblies, so the cost is real and with no source change it buys nothing. The
  engine rebuilds and reloads on its own schedule, and that reload disposes plugin windows — the click
  handler's marshalled tail treats `IsDisposing` as the normal end of a successful update, not a failure.
* **An abandoned git is killed with its process tree.** `Core/Utils/GitRunner.cs` bounds every call
  (30 s probes, 5 min pull) and, on timeout or cancel, kills the process tree: a `git pull` waiting on a
  credential prompt never exits by itself, and a git that outlives its caller lands files in the folder
  after the operation has been reported over. The runner is shared and argument-per-argument
  (hard constraint 11), which is what the CONTRIBUTING probe exercises against a real git.

Rejected: a plain `git pull` (merge commits inside a folder the user never chose to author in);
`stash` / `reset --hard` to force a dirty tree through (that decides the fate of the user's work, against
the plugin's standing rule that supplied state is data, not authority); recompiling unconditionally (a
reload for nothing, and it disposes the window on every click); a zip-download path beside the git one (a
second update mechanism to keep in sync, for a plugin whose install path is already `git clone`); doing it
in the engine's `PluginsWindow` (D1's lesson — plugin policy belongs in the plugin).

**Remaining:** needs `git` on PATH, and needs a git checkout — a copy installed from an archive is refused,
by design, with a message saying so. The pull takes the tracked branch tip: no pinning, no version
resolution, and no "update available" badge for the plugin itself (the `.installed.json` badge addresses
packs, and the plugin is not a pack). Native code is out of scope: both modules are `BuildNativeCode=false`,
so a scripts rebuild is the whole job — a future native plugin would need an editor restart, and the button
would have to say so.
## D17 — Saving a material surface must reload the asset · **resolved**

A pack install that generated a material produced an asset that rendered **pure black** until the user
reloaded it by hand in the Content browser. The surface graph was right — the file on disk proves it —
and the material the window assigned to the pack's models was the right asset. What was missing is the
half of a material the plugin never touched.

`Material.SaveSurface` **writes the asset**: it replaces the file and the asset's chunks and asks for the
shader to compile. The parts of a material the renderer binds — the compiled shader, the public parameter
table (`Material.Parameters`), the `MaterialInfo.UsageFlags` that decide which inputs exist at all — are
produced by the material generator during **asset load**. A material this plugin created in the running
session was loaded once, before the graph existed, so its loaded half is the engine's default graph:
no parameters, `UsageFlags = None`, nothing feeding BaseColor — a black surface. The file is correct; the
in-memory asset that gets rendered is not. Reloading re-enters the load path, which is exactly why the
content browser's Reload entry makes the material appear.

**Resolved: the plugin's surface owner saves and then reloads** —
`Core/Utils/MaterialGraphBuilder.cs`, `MaterialSurfaceOwner.SurfaceData` setter: `SaveSurface(surface, Info)`
→ `Asset.Reload()` → `Asset.WaitForLoaded()`, and a failed save or a failed load throws so the install
reports the material as failed instead of shipping a black one. The setter is the plugin's **only** way to
write surface data — the graph builder and `MaterialCreatorService` both go through it — so the rule lives
where every path, including the "Rebuild material" button and a reinstall over an existing material, has to
obey it. Those rebuild cases are the sharper version of the bug: there the asset is already loaded, and
without the reload the saved graph never reaches the asset at all.

This mirrors what the stock editor does. `FlaxEditor/Windows/Assets/MaterialWindow.cs` — the window behind
the content browser's Material editor — has the same shape in its `SurfaceData` setter: save, then reload,
then wait. Nothing here is engine-private: `SaveSurface`, `Reload` and `WaitForLoaded` are public on
`Asset`/`Material` in the 1.13 release assembly, which is what the `compat/` build compiles against (D1's
guardrail). Note `WaitForLoaded` returns **true on failure**, which reads backwards the first time and is
checked as such in code.

**Measured, not assumed.** `Core/Tests/MaterialReadyE2ETest.cs` (runtime gate `FLAX_AM_MATERIAL_E2E=1`, same
dev-gate policy as D4) runs inside a live editor against the first installed texture pack of the configured
sources, and reads the **loaded** material with no reload in between: registered, loads, is a surface, and
exposes the parameter table and usage flags the saved graph implies, on every model slot of the pack. Step 5
is the regression pin: it rebuilds the pack's material through the plugin's build path with the multiplier
parameters switched off and requires the loaded material to stop exposing `Color` / `NormalStrength`.
Run against an installed pack with the reload taken back out, that harness reported the loaded material with
**no parameters and `UsageFlags = None`** — the black material, stated in the engine's own terms — and with
the reload in place the same run is clean (7 passed / 7 failed → 14 passed / 0 failed). `Skip` covers a
machine with no source configured; every expectation is derived from the pack's own files (no source, vendor,
pack, variant or URL is named — the standing rule).

Rejected: `WaitForLoaded` alone, or a refresh of the asset info (neither re-enters the load path, so the
loaded half stays on the old graph); `Content.Unload` + reload (that is the asset's own `Reload` with extra
steps and a lost reference for anything holding the asset); a post-install "Reload all" pass over the pack's
assets (a window in which every material of the pack renders black, and the rebuild path has no such pass);
telling users to reload by hand; an engine-side fix in `SaveSurface` (D1's guardrail — plugin policy stays in
the plugin, and the stock material editor already reloads, so the engine is not the one missing a step).

**Remaining:** the reload is a synchronous asset load on the main thread, so a pack with many materials pays
one load per material inside the install (visible as install duration, not as a stall in the window); a
material the user edits in the material window afterwards is the engine's business, and this setter is not
involved there.

## D18 — Typing in the asset search fills the list; it does not rebuild it · **resolved**

The search box was slow on long sources — 1,046 packs / 6,564 files, 869 packs / 14,608 files, 521 packs /
8,169 variant files — to the point of stalling the editor for a keystroke, and every other list change paid
the same. Nothing about the search is expensive on data of that size; the cost was in how the list was
re-made, and the shape of the cost was **quadratic in the number of rows**.

`RebuildAssetList` disposed every row and built a new one per item. A row is not a leaf: `ListRow` is a
`Label`, a `Label` is a `ContainerControl`, and each row carries four child labels — so a 1,046-item list is
~5,200 controls created, laid out and destroyed **per keystroke**. And the panel that holds them starts
layout-locked (`ContainerControl` ctor sets `_isLayoutLocked = true`, which is exactly why the *first* build
of a session is quick) while the end of every rebuild calls `UnlockChildrenRecursive`, so from the second
rebuild on the panel is unlocked and Flax's own layout rules fire per child: `AddChildInternal` →
`OnChildrenChanged` → `PerformLayout` (`ContainerControl.cs:503-504`, `474-479`), `Control.Visible` →
`_parent?.PerformLayout()` (`Control.cs:861`), `OnSizeChanged` → every child's `OnParentResized` and then
`PerformLayout` (`ContainerControl.cs:1322-1333`). One `ContainerControl.PerformLayout` locks the subtree,
re-bounds every child, lays out every child, runs `VerticalPanel.PerformLayoutAfterChildren` (which sets
every child's bounds, and its `AutoSize` resizes the panel, which notifies every child again) and unlocks.
Doing that once per row is the quadratic: at 1,046 rows, 2.76 M `UpdateBounds` calls and 11 M lock/unlock
subtree visits **per rebuild**.

**Measured.** A model of the decompiled 1.13 layout code (`ContainerControl`, `VerticalPanel`, `Panel`, with
the same control flow and five controls per row) gives, per rebuild of an unlocked panel — 100 rows 3.7 ms /
27 k bounds updates, 700 rows 23 ms / 1.24 M, 1,046 rows 54 ms / 2.76 M, 2,500 rows 334 ms / 15.7 M — against
a locked panel: 0.18 ms, 0.24 ms, 0.38 ms, 0.97 ms. The model omits the real `Control` fields, the engine's
events, `Panel`'s scrollbar work, the real `Label`/font path and the 5 N allocations, so the editor cost is a
multiple of those numbers; the **shape** is the finding — a locked fill is linear, an unlocked one is
quadratic. `Panel.PerformLayout` also loops a second full pass while a child marks itself dirty
(`Panel.cs:575-592`), and `ResetAssetListScroll` forces a third; those are two passes per rebuild, not per
row, so they stay.

**Resolved: a rebuild is a fill.** The refill happens with the list's subtree layout locked
(`BeginListLayoutBatch` → `_assetScroll.LockChildrenRecursive()`) and is laid out **once** at the end
(`EndListLayoutBatch`), which is the same guard the engine's own `DisposeChildren` uses around its loop.
Rows are **pooled** between rebuilds: slot *i* is child *i* of the panel, which is what keeps the visible
rows in list order; a pooled row is bound once (`Clicked`/`Focused`/`OnArrow` → `OnRowActivate`) and reads
the item it currently shows from `Control.Tag`, so reuse re-points it at new data — per-item handlers would
pile up on a row that outlives the item it was built for, and each row would fire the selection of every
item it ever showed. Rows the filter does not need are hidden (`TrimRows`); the engine skips invisible
children in layout, drawing and hit-testing, and hiding a focused row defocuses it through the setter's
`ClearState`, which is what disposing it used to do. Typing is debounced (120 ms, flushed from `OnUpdate` —
the window already runs `OnUpdate` for its previews, so no timer, per D's "manual refresh only" spirit).
The filter is data-side now: a pack's searchable text is one cached haystack (`PackHaystack`) matched with
`IndexOf(OrdinalIgnoreCase)` and an early-out on a name hit, its file types a cached bitmask
(`PackFileTypes`), and its install record comes from one pass over the records
(`SettingsService.BuildInstalledIndex`) instead of a linear `FindInstalled` twice per row. The caches key on
the pack objects of a fetched manifest and are dropped where the pack list is swapped. **Measured:** filter on
the real manifests 0.75-1.0 ms and 1.7-2.6 MiB of garbage per keystroke → 0.03-0.5 ms and ~0 B; 1,046 install
records 6.3 ms per rebuild → one pass; layout as above.

Rejected: **debounce alone** (a ten-character query is ten rebuilds; it shortens the pain and leaves the
quadratic); **virtualizing a window of rows** (right for a list of tens of thousands; the row pool is the
same mechanism minus the offset bookkeeping, and no source here is that big — see Remaining); **pagination**
(the list is a browse-and-filter surface; a page break in the middle of a filtered result is a worse
interface than the scroll bar it saves); **an engine-side layout fix** (D1's guardrail — plugin policy stays
in the plugin, and locking the subtree during a bulk fill is the engine's own idiom, not a workaround);
**keeping the panel unlocked and adding rows in one batch** (a batch of `AddChild` calls on an unlocked panel
is the quadratic — the lock is the point).

**Remaining:** the pool grows to the largest list shown in a session (~5,200 controls for 1,046 rows) and
stays live, so the per-frame `Update` walk is linear in it — tens of microseconds, not the bug; if a source
grows to tens of thousands of packs the next step is a row window over the same pool (show rows
`[scroll/rowHeight, +visible]`, which the engine's drawing cull already assumes), and the search text could
be matched off the main thread, since the filter is pure data.

---

## D19 — Seeding the source list: a plugin ships a seed file, a project declares its own · **implemented**

A fresh install opens with an empty source picker, which is deliberate (D12: the plugin advertises
nothing). The cost of that rule showed up twice: a team that wants every project pointed at its own
catalog had to type the same URL into every checkout, and a project with no network — or a first-time
user of the plugin — had nothing to look at, because the only way in is **Add URL**. Seeding is the
question of who may put a URL into `Sources.json` without a click.
**Amended while implementing, on the requesting user's call ("the seed file needs to be in the plugin"):** a
seed kept in the project's `Settings.json` travels with a *project*, which is right for a studio catalog and
useless for the case that mattered most here - a plugin author who publishes a manifest and wants every
install to start with it, versioned with the plugin and refreshed by updating the plugin. So seeding has two
channels, and the plugin's is a file that lives next to the plugin's own project file.

**Resolved: both authors seed, and every seed names where it came from.** A plugin ships
`seed_sources.json` next to its `.flaxproj`; a project declares `seedSources` in its own `Settings.json`:
```json
// the plugin's seed_sources.json, next to its .flaxproj - ships and versions with the plugin
{ "seedSources": [ { "url": "https://flax.envision3dstudios.com/asset-manifests/global-manifest-list.json", "name": "Global Manifest" } ] }
```

```json
// the project's Content/FlaxAssetManager/Settings.json - committed with the project
{ "seedSources": [
  { "url": "https://team.internal/assets.json", "name": "Studio art" },
  { "url": "$(ProjectPath)/Manifests/studio_art.json" }
] }
```

`PluginSeedFile` finds **this plugin's folder** - by the running assembly's ancestors, then by the open
project's `References`, then by the documented `Plugins/<name>` - and every route is validated by this
plugin's own project file, never by a folder name (D16: a folder name is not identity), with a containment
check that refuses to read a folder outside the open project. `SettingsService.ApplySeedSources` then appends
every seed URL this project has not been seeded with yet, project list first and the plugin's file second,
and the log line names the channel each source arrived from. `Load` runs both, so a session's first fetch
already sees them; `ReloadSources` re-applies the project list, the rule `Sources.json` edits already follow,
while the plugin's file is read once per session, because a plugin's own files do not change under a running
editor - editing it takes effect on the next start, which is also what **Update Plugin** asks for.
`Sources.json` gains `seededUrls`: the record of which seed URLs have been applied here, from either channel.

The rules that make writing a source without a click safe:

* **A seed is applied once per URL.** Without `seededUrls` a seed is a source that cannot be removed —
  the user deletes it, the next editor start puts it back. With the record, **Remove** and **Edit**
  (rename) are honoured permanently and the seed stops being a nag. Deleting the line from
  `Sources.json` by hand counts as a removal, exactly as adding a line there counts as an addition.
* **The user's entry wins.** A URL that is already configured — added by hand before the seed existed —
  is recorded as applied and left alone; the seed's `name` and `enabled` are used only for an entry the
  seed creates. Seeding never overwrites a display name and never re-enables a disabled source.
* **URLs compare `OrdinalIgnoreCase`**, the way `AddSource` and `RemoveSource` compare, so a scheme- or
  case-spelling difference cannot smuggle a duplicate source in or hide a recorded removal.
* **Each channel stays in its lane.** A project's seed list is project data. The plugin's seed file ships
  with the plugin and lists only what its author publishes - this plugin names its author's hosted manifest
  index, the catalog its author publishes for anyone to add by hand, and no one else's source, so D12's rule
  (no bundled catalog, no default URL, no named third-party source) is intact by scope. The file is
  plain JSON, read with a 1 MiB cap through the same capped reader the network uses, and a project that wants
  none of it puts `pluginSeed: false` in its `Settings.json`. The last word about what registers in a
  project's source list stays with that project, which is the thing D12 was protecting; the plugin's seed
  adds URLs a user gets by choosing to install that plugin.
* **A seed is a source, not a way past a gate.** It lands in `Sources.json` and is fetched, validated,
  size-capped and code-install-confirmed like a typed URL; a seeded manifest that fails validation shows
  as `(error)` and installs nothing. Seeding makes a source **browsable**, never installed: no
  auto-install, no refresh timer, no pre-written install record.
* **The seed list accepts every URL form a source accepts** — `http(s)`, `file://`, an absolute path, a
  path relative to the project, and the `$(PluginPath)` (this plugin's folder, from the same discovery that
  finds its seed file), `$(ProjectPath)` and `$(EnginePath)` macros - because `FetchOneAsync` already
  resolves all of them. That is why the offline case needed no new code path: a manifest that ships inside
  the project, or inside a plugin, is a seed like any other.
* **Nothing is written when nothing changed.** A pass with no new seed leaves `Sources.json` alone, so a
  tracked file is not dirtied on every editor start, and a project with no seed list stays exactly as
  empty as D12 wants it.

Rejected: **a built-in default URL in the plugin** (breaks D12 and the no-named-source rule, and makes
the plugin answer for a catalog it does not review); **auto-adding the bundled example manifest on
first run** (the plugin's own `docs/example_manifest.json` is a fine seed for a project to *write*, and a URL
the user never asked for landing in a tracked file is the category of thing D12 refuses); **re-applying
seeds on every start** (a source that returns after **Remove** is not a seed, it is a bug); **a
`-FlaxAmSeedManifest` command line / `FLAX_AM_SEED_MANIFEST` seed** (the natural next step for headless
CI, and a one-line input into this same method — the E2E harness would use it; left out because it is a
second input channel for a problem a project file already solves, and every input channel is one more
channel to document and keep contained); **seeding `.installed.json`** (an install writes remote bytes
into the project, the one action this plugin takes only on a click); **`seedSources` inside
`Sources.json`** (one file would carry both "what is configured" and "what the team asked for", and the
**Edit List** affordance — whose whole job is the configured list — becomes a file a user is told not to
break).
Rejected again, at first and correctly for the shape I first wrote: **seeds only in the project's
`Settings.json`, with no file in the plugin**. It answered the team-config problem and left the plugin author
with nothing, which is why it was amended above; keeping the plugin's channel contained (its own folder, its
own manifest, project opt-out, applied once) is what made it acceptable.

**Blast radius:** `AssetSourceConfig.SeededUrls`, `FlaxAssetManagerSettings.SeedSources` and
`FlaxAssetManagerSettings.PluginSeed`, all defaulting to what an existing file implies, so current files load
unchanged and a file written by this build is read fine by an older build, which ignores the fields. One new
file - `Core/Utils/PluginSeedFile.cs` (plugin-folder discovery, the seed-file read, the `$(PluginPath)` value)
- one new public property and one new private method on `SettingsService`, a restructured
`ApplySeedSources`, and one macro expansion in `AssetSourceManager.FetchOneAsync` beside the existing ones.
The window, the installer, the validators and the install records are untouched. New plugin file:
`seed_sources.json` at the plugin root, listing one URL its author publishes about their own catalog.
`example_manifest.json` moved to `docs/example_manifest.json` - a format demonstration to be read beside
`docs/MANIFEST_SPEC.md`, not an install target - with `README.md`, `AGENTS.md`, `CONTRIBUTING.md` and the
issue template following. README, `AGENTS.md` and `docs/MANIFEST_SPEC.md` §11.6 state the new fields and both
seed channels.

**Verified:** compiles clean - through `Flax.Build` on a host project, and against the 1.13.7013 editor
assembly with `-warnaserror`, 0 warnings - and live in the editor, across four starts. A project with no seed
record logs `plugin seed file '<plugin>/seed_sources.json' (found via the reference
'<plugin>/FlaxAssetManager.flaxproj' of 'FlaxAssetManagerTest.flaxproj') lists 1 source(s)`, then
`seeded source '$(PluginPath)/example_manifest.json' from seed_sources.json (plugin)`, then fetches that
manifest **from disk** (`Manifest from $(PluginPath)/example_manifest.json is 14 assets`, no network) and
records the URL in `Sources.json` `seededUrls`. The next start logs the file, applies zero seeds and writes
nothing (a seed is applied once). A project with `pluginSeed: false` logs that the plugin's seed file is not
applied and registers nothing. The project channel was verified the same way earlier: `seeded source '<url>'
from Settings.json seedSources`, recorded, and silent on the next start. **Not clicked through:** that
**Remove** and **Edit** (rename) keep a seeded source out permanently - the record makes it so by
construction, the add-on-start path is the one that was run, and a recorded seed adding nothing on a later
start is the half of that rule that was exercised.
A later start, after the shipped file was edited to name the author's hosted index, recorded that URL in
`seededUrls` and left the identical already-configured source exactly as the user had it - a seed adds a
source, it never rewrites one.
The quoted logs name `$(PluginPath)/example_manifest.json`, the path from before the example manifest moved
to `docs/example_manifest.json`; the macro expansion and the on-disk fetch they show are the same code path
the moved path uses, unchanged.


## D20 — Generating a manifest from a GitHub repository · **implemented (the window's layout is asserted; the buttons are not clicked through by a human yet)**

Every line of this plugin up to now reads a manifest. Nothing wrote one, and that is the reason there is
nothing to browse: writing `files[]` by hand - a URL, a relative path and a type for every asset, with the
raw URL spelled correctly for each and the type guessed from a file name - is the part of publishing a pack
that people skip. The generator exists to remove that work: paste a repository URL, get a manifest this
plugin can install.

**The decision that shapes the rest: a file is catalogued by reading the bytes of the URL that will be
published for it.** Not by trusting the git listing, not by mapping extensions, not by assuming
`raw.githubusercontent.com` serves the file. Before an entry is written the generator issues the same ranged
GET (`bytes=0-127`) that a user's install would eventually issue, and that one request answers two questions
at once: this URL resolves, and this file *is* what the entry will claim. Everything the manifest promises is
something the generator has seen. The cost is one small request per asset - bounded by
`MaxCatalogueFiles = 2000` files and `MaxConcurrency = 6`, the same width an install uses, for the same
reason: the number of requests is a courtesy to the host.

**URLs are pinned to a commit, never a branch.** A manifest carries a `version`, and an install compares
against it; if the URLs behind it drifted when a branch moved, two manifests with the same version would
describe different bytes, and "Update" would be a lie. So the request resolves the repository and ref once
(`GET /repos/{o}/{r}/commits/{ref}`), and every published URL - raw or LFS - names the resulting SHA.

**Git LFS is resolved at generation time, because a Flax repository on GitHub very often is LFS-stored.**
For an LFS-managed `.flax` file, `raw.githubusercontent.com` returns a ~130-byte pointer, and the manifest
would publish an entry that downloads text - the install then fails on a file that looks like a broken
asset, far from the cause. So when a prefix begins with `version https://git-lfs.github.com/spec/v1`, the
generator re-reads the same path on GitHub's LFS media host and publishes *that* URL only when it answers
with non-pointer bytes; the real file size comes from the response's `Content-Range`, not from the git tree,
which reports the pointer's size. A repository that serves pointers from both hosts gets the file refused,
with the reason, rather than published broken.

**No entry gets a guessed type.** A `.flax` file's type comes from its own header (the engine writes the
asset type name into the file from storage version 8 up; older files carry none, so they are refused with
that reason rather than guessed from the file name). Everything else - the sources a repository ships beside
its built assets - is typed by an extension this plugin knows. `FlaxAssetTypeCatalog` maps the engine type
names it has evidence for (`SkinnedModel` → `Model`, `MaterialInstance`/`HLSLMaterial` → `Material`,
`MaterialFunction` → `MaterialNode`, `CubeTexture`/`SpriteAtlas` → `Texture`, ...) and refuses the rest with
a named reason: no bucket in the format (`ParticleEmitter`, `FontAsset`), derived import data rather than
authored content (`RawDataAsset`, `CollisionData`), or a type from a newer engine than this build knows.
A manifest full of entries whose type was guessed from a path is a manifest that installs the wrong thing.

**Nothing is skipped quietly.** Every blob the scan does not catalogue gets a one-line reason, and the
window shows those reasons grouped and counted - `19 repository plumbing`, `6 no file type for a particle
emitter` - because the question a publisher asks of that list is "is my catalogue complete", which is a
question about reasons, not about the four-thousandth `.json`. The full per-file list goes to the log, so the
summary is a reading aid and never a filter.

**A loose image is judged with its folder.** A `.png` is normally a `Texture`, but a pack of images with PBR
role names (`_albedo`, `_normal`, ...) is not a pile of textures - it is a material the plugin can build, and
installing it as `MaterialTextures` is what makes the material pipeline run. So an image becomes
`MaterialTextures` only when its name carries a recognised role *and* its folder holds no built asset; an
image sitting beside a `.flax` material is that material's own texture, already used by something.

**The document has to leave the machine, so that is the last step the UI owns.** A scan produces a JSON in
memory; the window writes it to `Content/FlaxAssetManager/manifests/<source_id>.json` - beside the plugin's
own settings, not inside an installed pack's folder, where uninstall pruning would eat it - refuses anything
larger than `HttpStream.MaxManifestBodyBytes`, because a manifest the plugin itself cannot fetch is not a
manifest, and offers two exits: copy to clipboard, or **Add as local source**, which registers the
project-relative path (a source URL already accepts one) and fetches it, so an author can install their own
pack and see it work before publishing anything. The rest - uploading the file somewhere a URL reaches it -
is deliberately outside the plugin: publishing needs credentials, and credentials are a PRD non-goal.

**Two serialization bugs surfaced only because something finally wrote a manifest.** `FileAssetTypeConverter`
had `CanWrite => false`, so a written manifest carried `"type": 5` - and then failed to load with
`Invalid FileAssetType: ''`, because the converter reads names and rejects numbers by design. `PackType` was
annotated with a plain `StringEnumConverter`, which writes `"AssetPack"` while the spec and every manifest in
the wild say `"assetPack"`. Both were invisible while the plugin only read manifests; both are fixed in the
models, and the harness now round-trips the emitted document through the plugin's own reader.

**Rejected:** **`git clone` / `git ls-tree` locally** (needs git and a checkout of a repository the user only
pointed at, and produces paths, not proof that the published URL works); **typing by extension for `.flax`
files** (the extension is the same for every asset type in the engine - the header or nothing); **publishing
an unknown `.flax` type as `Material` because it came from a `Materials/` folder** (a folder name is not a
type); **branch-pinned URLs** (above); **a publish button that pushes to GitHub** (auth, and a plugin that
writes to a repository is a different risk surface than one that reads it); **a `sha256` in every generated
entry** (the generator has 128 bytes of each file, not the file; writing a hash would mean downloading every
asset, which is the install, not the catalogue - D11's hash policy stays open); **bundling or seeding a
generated manifest** (D12: the plugin ships no catalog, and D19's seed channel is for the author's own
published URL, not for output produced on someone's machine).

**Blast radius:** new engine-free code - `Core/Utils/FlaxAssetFormat.cs` (header magic, storage version, the
type name, LFS pointer detection), `Core/Utils/GitHubRepo.cs` (parse `owner/repo`/URL/`/tree/ref/path`, build
raw/LFS/HTML URLs at a commit, encode a `.`-only segment as `%2E` so a path cannot silently become
traversal), `Core/Utils/FlaxAssetTypeCatalog.cs`, `Core/Utils/PackNaming.cs` (ids, unique suffixes, file
names), `Core/Services/ManifestGeneratorService.cs`, `Core/Services/GeneratedManifestStore.cs`; one new
window (`UI/ManifestGeneratorWindow.cs`) with a Tools menu entry and a browser-window button; `HttpStream` grew
`ReadPrefixAsync` + `PrefixReadResult` (and its retry helper now sends a `Range` for a prefix read);
`SettingsService` grew `RelativeToProject`. Two model annotations changed, both of which make the plugin
write what it can already read. Nothing in the install, material, uninstall or seeding paths changed.

**Verified:** `tools/manifest-gen-harness` - a plain .NET harness that links the plugin's compatibility
assembly, so the checks run the real `AssetSourceManager.ValidateManifest` rather than a copy of the rules -
**194 offline assertions, 0 failures** (URL parsing and escaping, the header reader, the type catalog and its
refusals, pack ids, the emitted shape through the plugin's validator, the skip summary) plus live scans of a
public repository: a full-repository scan catalogued 130 files (27 Texture / 48 Material / 16 Model /
39 Shader), served some files from the LFS host, `installs code` false, 18 live assertions passed; a
folder-scoped scan with sources included and per-type grouping catalogued 93 files including 7 `Script` files,
`installs code` **true**, 20 live assertions passed, and every spot-checked published URL downloaded as its
asset type. Both build gates pass: the compat build against the 1.13.7012 editor assembly with
`-warnaserror`, 0 warnings, and the engine's own builder on a host project (`Flax.Build -build`, 1.14.8001),
which is the gate that matters for the editor's script build - the first version reached the editor with
`error CS1069` on `new UTF8Encoding(false)` (a type forwarded to `System.Text.Encoding.Extensions`, which the
engine's C# build does not reference) while the compat project, which references the whole framework, was
happily clean.

**The window opened blank, and screenshots could not have told me.** The report was "a blank window". Every control
was constructed, `Visible = true`, non-zero bounds; the dump that settled it printed one panel at `(8,6,1740x1286)`
— the skip-list `Panel(ScrollBars.Vertical)` with its opaque `Theme.BgAlt`, covering the whole client area from 6px
below the top. `Margin`'s constructor is **`(left, right, top, bottom)`** (`Margin.cs:89`), and the window had passed
every y into the *second* slot, so the panel's `Top` came from a `6` written as a right inset. Two more engine facts
came out of the same dump, both measured rather than assumed: a bottom-anchored control is placed at
`parentHeight + Offsets.Top` (so it needs a *negative* Top; its `Bottom` offset is not a margin the way `StretchAll`'s
is), and assigning `Offsets` **squashes a `Height` set earlier in the initializer** — the status bar arrived 0px tall.
Order, therefore: `AnchorPreset`, then `Offsets`, then `Height`.

The fix is pinned by `Core/Tests/GeneratorWindowLayoutTest.cs` (`FLAX_AM_GEN_LAYOUT=1`, runs `-headless`): it builds
the window and asserts the tree — every band non-empty and on-screen, the fields, actions, catalogue and list in
non-overlapping bands, the skip list between the fields and the status bar. It reports **111 passed, 0 failed**. Its
worth is a **negative control**: putting one `Margin` back the way it was turns the same run into **87 passed,
24 failed** and names each control being covered (`the skip list does not cover the TextBox at y=36 (overlap 22px)`).
D18's lesson generalises to windows, not just lists: `Visible` and a screenshot answer "is it there", only the tree
answers "is it on top of something else".

**Then: "the Open Repository button remains disabled."** Same window, different layer, and the control tree could
not have told me — the button was laid out fine; nothing ever turned it on. It was constructed `Enabled = false` and
the only code that set it true ran at the end of a scan, so on the window's first frame it was dead grey: precisely
the moment you want to read the repository you are considering publishing from. The state also ignored the thing it
acts on. So the button now follows the Repository field through `TextChanged`, enabling whenever the text parses,
independent of `_scanning` (opening a browser cannot disturb a scan), and `ClearResult` no longer touches it — its
predicate is the same parse the click handler runs, which is rule 14's rule restated: **one predicate between what a
button promises and what the click does.** The layout check grew the assertions for it (type `owner/repo` → enabled,
clear → disabled) and its own negative control: removing the `TextChanged` hook turns the run from **116/0** into
**114/2**. Worth naming the difference in evidence: the blank window needed the *tree*, this one needed the
*handler wiring* — a screenshot would have shown neither.

**Then: "the text in the lower box overlaps itself."** Third layer of the same window. A skip row was ONE label
holding two lines (the reason, then a few paths it covers) at a hand-written `Height = 30f` — shorter than two lines
of caption text — and `ClipText` was off, deliberately, so a path would not be cut at its folder. So each row drew
past the bottom of its box and into the row beneath. The `Margin` I had set on the rows to space them was doing
nothing at all: `VerticalPanel` positions children from `Height + Spacing` and never reads the child's `Margin`
(`VerticalPanel.cs:65`).

What I did not do is pick a bigger number. Two ways of getting the height from the text were tried and both were
rejected by measurement: `Label.AutoHeight` produced **`∞`** heights and **`NaN`** positions for a label that
stretches horizontally inside a scroll panel, and calling the engine's own layout (`Font.MeasureText`) from the
scan's main-thread callback returned `∞` for a single `"Ag"` — the editor's font answers `∞` before it has ever been
drawn with, so a "measured" height was the fallback with an infinity in it. The rows are therefore **one label per
line**, each at the height `TextLabelStyle.Caption` gives a line (the same height every other caption line in this UI
uses), with `ClipText` on so a line too wide is cut rather than laid over its neighbour. Overlap is now impossible by
construction instead of impossible by arithmetic.

The honest gap this leaves: **whether the text fits the font is not verifiable headless**, and a check that quietly
skips a thing is worse than one that admits it — so the check logs `caption line height is not measurable in this
session (∞px) - the fits check below is skipped` when the font has not been initialized, and runs the fits assertions
when it has. The structural assertions run either way (rows stack in order, each row is one line, the list is as
tall as its rows): **158 passed, 0 failed**; put the two lines back into one 30px label and it reports **132 passed,
6 failed**, naming each row (`skip row 0 is one line, not 2`).

**Then: clicking "Write manifest file" threw.** `Could not find file '…/manifests/octocat.example-repo.json'`
out of `System.IO.FileInfo.get_Length()`, inside `Window.OnMouseUp`. The stack pointed at my own status line, but the
fault was two files away: `GeneratedManifestStore.TryWrite` created the folder, filled in its out-parameters and
returned `true` — the `File.WriteAllText` call was gone, lost when the encoding argument was stripped to fix the
`CS1069`. So the UI reported a write that had not happened, enabled *Add as local source* and *Open file*, and the
user found out one click later.

The exception was the least interesting part. The method's contract — `true` means "the manifest is at `fullPath`" —
was unenforced, and nothing in the plugin's test surface could see it: every offline rule works on strings in memory,
and this is a promise about the filesystem. So the fix is not the missing line alone. `TryWrite` now writes and then
**reads the file back** (does it exist, are the bytes on disk the bytes handed in) and refuses with a reason
otherwise; the status line reports the size from that read-back count, so the UI no longer opens a `FileInfo` on a
path it merely hopes exists. The contract is enforced by the code that makes it, which is the only place a caller can
not get it wrong.

And the class moved into the harness: `OfflineGeneratedManifestStoreRules` runs it against a temp project in plain
.NET — real writes, the absolute and project-relative spellings resolved back to the same file (that relative string
is what a source list gets, so it is load-bearing), one file after a regenerate, no BOM, oversize refused with
nothing left behind, a `../../evil` source id contained, every refusal leaving no file. **218 passed, 0 failed**;
the negative control is the shipped bug itself — write commented out *and* the read-back guard disabled so it still
returns `true` — which gives **194 passed, 5 failed** naming the missing path. Fourth bug in this window, fourth
different kind of evidence: the tree for layout, the handler wiring for state, the row shape for text metrics, and the
filesystem for a promise about files.

**Then: "can a user download one asset at a time?"** They could not. Three groupings existed and all three decided
how many packs to make by *partitioning the scan* — by folder, by type, as one — while the question was about the
granularity of a **download**: a user browsing a repository of loose assets wants one material, not that folder,
not "all materials", and certainly not the whole repository. Install is per pack, so per-asset choice means
per-asset packs, and the only real decision is what "an asset" is when the files disagree.

**The unit is the asset, not the file.** The tempting implementation — one pack per file — is a lie of granularity:
it offers `brick_roughness_4k.png` as a download, and a lone roughness map is not a thing anyone can install. It is
not a material (the material builder keeps the first texture per role, so the generated surface would be one box
wide), and installing three packs to get one usable texture set is worse than not offering the choice. So the unit
is *same folder + same stem*, where the stem is the file name with the **role token removed** and nothing else
removed — `MaterialRoleDetector.SetStemOf`, because that class already owns the answer to "which part of this name
is the role" and a second copy of that knowledge would eventually disagree with it. `brick_albedo`, `brick_normal`,
`brick_rough` are one entry. `brick_albedo_4k` and `brick_albedo_2k` are two: a tier is not a role, and 2k against
4k is exactly the choice a user on a laptop wants to make. A built asset joins the entry of the maps named after it
(`Rock.flax` + `Rock_Normal.png`), because those bytes are one asset by any reading.

Two consequences that were not obvious until they were tested. **Case:** `Rock_Normal.png` and `rock_albedo.png` are
one asset in any repository, so the grouping key is lower-cased — but the *id* and the *name* keep the author's
casing, because an id that folds case renames an entry whenever the tree order picks a differently-cased first file.
**Repetition:** one entry per asset multiplies names, and repositories repeat names (`thumb.flax` is everywhere),
so a pack id carries its folder (`Wood_thumb`) and a repeated name says which folder it is in (`thumb (Wood)`) —
the folder the scan was scoped to is left out, because every row would then carry the same suffix and say nothing.

Verified where the decision lives: `OfflinePerAssetRules` builds a 10-file catalogue — a material, four of its maps
(one differing only in case), two 4k maps, one 2k map, a model, and two `thumb.flax` in different folders — and
asserts the collapse to 6 entries, the tiers apart, paths bare, ids unique and readable, categories right, and the
other three groupings unmoved: **243 passed, 0 failed**. Two negative controls, one per half of the decision:
per-file identity gives 10 entries where 6 were asked for (3 failures), and measuring paths from the scan folder
instead of the asset's own folder re-creates the folder grouping's double-prefix bug one level down (1 failure,
naming the path). A live `--group=asset` scan of a large engine content folder (thousands of blobs, LFS-backed
content) gave 67 entries with zero duplicate names. And because a picker index reaches a service enum through a `switch` with a `default`
arm, which degrades silently, the window's check now asserts the four items map one-to-one onto the four groupings:
remove the `Each asset` arm and it reports **2 failed**, naming both the arm and the neighbour it collapsed onto.

**A QA pass then broke the set rule with real filenames.** The rules above were written against names I invented
(`brick_albedo`), which is how a naming rule gets 250 green checks and still ships a wrong material. Pointed at the
PBR sets already on this machine, two defects appeared — one of them predating this feature entirely.

`MaterialRoleDetector` took the **first** role token it found. Real conventions write `<set>_<role>_<tier>`, and set
names routinely contain a role word, so `metal_plate_roughness_4k.jpg` matched `metal` at position 0 and was
catalogued as a **Metallic** map — the generated material would wire a roughness image into the Metalness input,
and nothing downstream would look wrong, which is the worst kind of wrong: silent, and discovered as "the material
looks odd" months later. The same leftmost-match rule fed the new grouping its poison: the stem came out
`plate_roughness_4k`, so one material's maps became five entries — exactly the single-map entry the set rule exists
to prevent, re-created by the code underneath it.

The fix is positional, not lexical: the **rightmost** role token wins, because in `<set>_<role>_<tier>` the role is
the token nearest the tier, while a set's name may contain role words anywhere. The second defect was adjacent: a
qualifier hanging off the role survived removal, so a set shipping its normal map per graphics API (`nor_dx`,
`nor_gl`, `normal_directx`) produced `dirt_dx_2k` and `dirt_gl_2k` as separate stems. Qualifiers (`map`, `dx`,
`gl`, `d3d`, `ogl`, `opengl`, `directx`) now go with the role — **on the tail only**, because that is where every
convention that carries one puts it, and a set genuinely named `wall_gl` keeps its name.

Both are recorded as rules over names shaped like real ones (`OfflineRealNamingRules`), including the grouping
consequence (two materials in a folder → two entries, each a complete set), and the shipped behaviour is the
negative control: first-token matching with no qualifier stripping reproduces **6 failures** that print every bad
stem. Offline now totals **254 passed, 0 failed**; live is unchanged (same catalogue, identical per-type counts),
and that live scan contributed one merge worth naming — `IconsAtlas.flax` and `IconsAtlas.psd` in one entry, since
a built asset and the source named after it are one thing. The habit to keep: when a rule reads a filename, test it
against filenames you did not write.

**Still not verified:** that a human has clicked the window through in a running GUI editor — scan → write →
Add as local source → install, and an LFS-backed repository installed from a generated manifest. The layout is now
asserted; the flow is not.
