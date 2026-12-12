# MacBookLibConnect — Port Plan

Port of [BookLibConnect](https://github.com/audiamus/BookLibConnect) (Windows/C#/WinForms) to macOS: a cross-platform .NET 11 Native-AOT core class library + a native SwiftUI app.

**How to use this file (resume mechanism):** Each executing agent does exactly ONE task from Section 3, in order. When finished, it MUST:
1. Tick the corresponding `- [ ] Task N:` checkbox in Section 4 (change to `- [x]`).
2. Update the "Current state / next step" note at the top of Section 4.
3. Commit the work (and the plan.md update) with a message referencing the task number.

If this file is missing the note, pick the first unticked task in Section 4.

---

## Current state / next step

> **State:** Task 13 done 2026-12-12 — SwiftUI app scaffold + MBLC interop integration (plan Section 2.3 Swift↔core). (1) **Xcode project** `macos/MacBookLibConnect.xcodeproj` (SwiftUI macOS app; scheme `MacBookLibConnect`) — generated from `macos/project.yml` with **XcodeGen 2.49.1 (brew-installed; recorded choice: generated-from-spec beats a hand-rolled pbxproj and validates directly via xcodebuild)**; the generated .xcodeproj IS committed so the bare acceptance command works. **Deployment target macOS 15.0** (modern SwiftUI baseline, well within the Xcode 27.2 / SDK 27.2 support range — recorded in project.yml). **Signing: CODE_SIGNING_ALLOWED=NO** (local dev builds unsigned; the embed script ad-hoc-signs the dylibs so they stay loadable if Developer ID signing is re-enabled for distribution). (2) **MBLC module wiring:** `SWIFT_INCLUDE_PATHS=$(SRCROOT)/Interop` — clang's module importer discovers `macos/Interop/module.modulemap` (`module MBLC`) on the header search path → `import MBLC` resolves + compiles (verified by a swiftc probe and the app build; a module map — not a bridging header — is the right mechanism for an app target). (3) **Pre-build Run Script** `macos/Scripts/embed-core.sh` (before Compile Sources): invokes `src/Core/publish-macos.sh` when the core dylib is missing or stale vs the C# sources (`MBLC_FORCE_PUBLISH=1` forces; incremental by design — the AOT publish is minutes-slow and the supervisor Verify gate re-runs it regardless), asserts both artifacts + the mblc_* export count (gate-integrity note), copies **BOTH** `libMacBookLibConnect.Core.dylib` + `libe_sqlite3.dylib` into `Contents/Frameworks`, adds an `@loader_path` LC_RPATH to the bundle COPY of the core dylib (the AOT dylib ships with NO LC_RPATH and e_sqlite3's own install name is a relative build path — the runtime dlopen of bare `libe_sqlite3.dylib` then resolves next to the core; the publish-folder original is NOT modified), ad-hoc-signs both. Link flags: `-lMacBookLibConnect.Core` (the assembly name keeps its dot; the plain -l form maps lib+name+.dylib — Xcode 27's linker REJECTS the `-l:name` exact form); rpaths via the `LD_RUNPATH_SEARCH_PATHS` build setting (`@executable_path/../Frameworks` + `@loader_path/../Frameworks`) instead of `-rpath` in OTHER_LDFLAGS — Xcode 27's toolchain already injects the executable_path rpath by default, so the explicit duplicate made ld warn "duplicate -rpath ignored" (fixed 2026-12-13). **Clean-path fix (2026-12-13, right after the initial Task 13 commit):** the phase's publish runs as `env -u TARGETNAME publish-macos.sh` — Xcode exports `TARGETNAME=<target>` into every Run-Script phase env and MSBuild imports env vars as properties, so `TARGETNAME` hijacked the SDK's `$(TargetName)` (normally `$(AssemblyName)`) and the publish emitted `libMacBookLibConnect.dylib` (no `.Core`) → the artifact check failed the build on a fresh checkout (reproduced; `TARGET_NAME`/`PRODUCT_NAME`/`PROJECT_NAME`/`EXECUTABLE_NAME`/`PRODUCT_MODULE_NAME`/`PROJECT` each verified NOT to collide; `publish-macos.sh` itself untouched; also kill stale MSBuild worker nodes — `ps aux | grep nodemode` — nodes spawned in a TARGETNAME-era phase env hold that stale env and can reproduce the wrong name despite the fix). Two hardenings the same night: the phase invokes `Scripts/embed-core.sh` BY PATH (one-line shellScript `"${SRCROOT}/Scripts/embed-core.sh"`) instead of XcodeGen's `path:` key, which FREEZES a copy of the script into the pbxproj at generation time (an embed-core.sh fix silently did not apply until regeneration); and a shared scheme `xcshareddata/xcschemes/MacBookLibConnect.xcscheme` is now generated (`scheme: {}`) + committed so `-scheme MacBookLibConnect` no longer rides on implicit target-name resolution. (4) **CoreBridge** (`macos/MacBookLibConnect/CoreBridge.swift`, @MainActor ObservableObject singleton): the C event callback is registered via a NON-CAPTURING closure → raw Cdecl function pointer (NO managed delegate / @convention(block) — UB across the AOT boundary); it fires on core WORKER threads, copies the event into an immutable `MblcEventSnapshot` (message freed via mblc_string_free), and hops to the main actor (`Task { @MainActor in }`) before any SwiftUI state is touched. `MblcString` = RAII owner of core-allocated strings (NativeMemory.Alloc — freed EXCLUSIVELY via mblc_string_free with the exact returned pointer; NEVER free()); list results are the exception — `mblc_profile_list_free`/`mblc_book_list_free` free array+strings wholesale, so list-item strings are copied to Swift values first and never MblcString-wrapped (that would double-free). Every BLOCKING export (mblc_init / login_complete / profiles_list / profile_select / profile_remove — up to 120 s) runs in `Task.detached` (never the main actor); non-OK statuses throw `MblcCallError` carrying `mblc_last_error()` detail; bools map int32↔Bool; op handles: `startLibrarySync` / `startConvert` return the positive handle and `waitForOperation` polls `mblc_op_status` (MBLC_RUNNING=-1000) as the async completion path alongside the OPERATION_COMPLETED event. (5) **App entry + smoke button:** placeholder window (`ContentView`) with a "Core version / init" button → `CoreBridge.runSmokeTest()` = `mblc_init(dataDir=~/Library/Application Support/audiamus/MacBookLibConnect [Q3 as corrected in Task 3], logLevel 1)` + `mblc_version()`, result displayed + a live bounded event list. (6) **Headless interop smoke** (`macos/Tools/mblc_smoke.c` dlopen harness — the REQUIRED verification): dlopens the published dylib, dlsyms mblc_init/mblc_version/mblc_string_free/mblc_last_error; `mblc_version` → **"MacBookLibConnect.Core 0.14.1"**; `mblc_init(<temp dataDir>, 1)` → **status 0 (MBLC_OK)** → "SMOKE PASS: C ABI + dylib load + libe_sqlite3.dylib resolution verified" (the harness binary needs an rpath / DYLD_FALLBACK_LIBRARY_PATH to the publish dir for the bare-name e_sqlite3 dlopen — exactly what the app binary's @executable_path/../Frameworks rpath provides; WITHOUT it mblc_init fails with a type-initializer exception — proven both ways). **GUI best-effort ALSO passes:** an `MBLC_SMOKE=1` launch hook (`MacBookLibConnectApp.init`) runs the smoke test without GUI interaction and prints "MBLC_SMOKE: OK — core MacBookLibConnect.Core 0.14.1 initialized (…)". **Embedded dylibs confirmed** in the built .app (Debug: Xcode 27's debug-dylib split — MacBookLibConnect.debug.dylib links `@rpath/libMacBookLibConnect.Core.dylib` with both rpaths; Release: the main binary links it directly; both bundles carry libe_sqlite3.dylib + the @loader_path rpath on the core copy). **Verification:** `xcodebuild … build` Debug AND Release → **BUILD SUCCEEDED, 0 warnings**; `clang -fsyntax-only macos/Interop/include/mblc.h` passes (header unchanged); `dotnet build` 0/0; `dotnet test` 111/111; AOT publish re-run (sequentially — see the obj/-race note below) → 0 IL warnings, **24 mblc_* exports** (the core is NOT modified by this task; publish-macos.sh is untouched too). **Clean-path re-verification (2026-12-13, post-fix):** publish/ wiped → `xcodebuild … build` → the phase published `libMacBookLibConnect.Core.dylib` under the CORRECT name and embedded BOTH dylibs (24 exports) → **BUILD SUCCEEDED** (Debug AND Release, exit 0; the only line matching "warning:" left in the logs is the benign Xcode-toolchain `appintentsmetadataprocessor` metadata note); dlopen harness re-run against the fresh dylib → SMOKE PASS; GUI `MBLC_SMOKE=1` hook → OK on the rebuilt bundle; `clang -fsyntax-only` on mblc.h still passes.
> **Next step:** Task 14 — SwiftUI feature screens on top of the existing CoreBridge API surface (profiles/login: region picker + mblc_login_begin URL via NSWorkspace + paste-URL → mblc_login_complete + profile list select/remove; library view: book table with EConversionState semantics + resync + cover images; settings: NSOpenPanel dirs + quality picker + toggles via mblc_settings_*; convert view: selection → mblc_convert_start + per-item progress/cancel driven by the event callback — the full contract is documented in the CoreBridge.swift header). **Supervisor reordering (2026-12-12, still in effect):** Tasks 9/10 swapped — BookLibrary+DownloadDecryptJob+AaxExporter precede AudibleApi+AudibleClient, because `AudibleClient.cs` constructs concrete `BookLibrary` (and both Audible classes hold concrete `BookLibrary` fields) while `BookLibrary.cs` has zero references to them; the old order would not compile.
> **Blocked on human decision?** None blocking. Q1/Q5/Q6/Q7 resolved in Section 5 (Q5–Q7 recorded by the user 2026-12-12); Q2's default executed in Task 4; Q3's premise corrected during Task 3 (default stands — data dir lands in `~/Library/Application Support/audiamus/MacBookLibConnect`); Q4 settled in practice by Task 10's verification (AAXClean 3.1.0 is AOT-clean in-process — no vendor+patch, no shell-out needed); Q8–Q10 proceed with the plan's documented defaults unless the user objects (Section 5). The Task 7 non-blocking flag is **RESOLVED (2026-12-12, supervisor decision): KEEP the buggy `ProfileKeyEx.ToString()` output for fidelity** — `ProfileKeyToStringTests.cs` pins the actual output and the comment marks it intentional; do NOT fix the missing parens. Task 12 raised no new open questions; its deviations (documented in the test-file headers) include none requiring a user decision — the notable one for future work: the `ExtractJsonStructure` array-of-scalars null limitation is an UPSTREAM behavior kept verbatim (the test name says so). Notes for Task 14 (from Task 13, still standing): (a) the imported C enum rawValue types DIFFER — MblcEventKind/MblcSettingsKey import with UInt32 rawValue (clang picks an unsigned underlying type for all-nonnegative enums) while MblcStatus imports Int32; MblcEvent.kind is Int32 — CoreBridge exposes Int32 `EventKind` constants for event kinds, and settings keys are passed as `MblcSettingsKey` (the MBLC_SETTING_* globals or `MblcSettingsKey(rawValue: UInt32(i))`); (b) link the core with `-lMacBookLibConnect.Core` — Xcode 27's linker REJECTS the `-l:name` exact form; (c) do NOT run `dotnet build` and `xcodebuild` (whose embed phase may publish) CONCURRENTLY — they race over the Core's `obj/project.assets.json` (NETSDK1047; hit once during Task 13 verification, fixed by re-running sequentially; the embed phase only publishes when .cs files are newer than the dylib, so the window is narrow but real); (d) the event callback fires on worker threads (CoreBridge already marshals to the main actor — Task 14 consumes `recentEvents`), core-allocated strings must be freed with the matching mblc_*_free function passing the exact returned pointer (MblcString handles standalone strings; list items are freed wholesale by the list-free functions — never wrap those), and every export requires its explicit `EntryPoint` property to survive AOT trimming (see the MblcApi.cs header note); (e) XcodeGen gotchas (verified 2026-12-13, cost an evening): `preBuildScripts[].script:` must be a PLAIN STRING — a YAML list SILENTLY DROPS the phase from the pbxproj; the shellScript text reaches /bin/sh RAW, so use shell syntax `${SRCROOT}` (Xcode build-settings syntax `$(SRCROOT)` arrives as a command substitution and fails with `SRCROOT: command not found`); XcodeGen passes both `$VAR`/`$(VAR)` forms through generation verbatim. XcodeGen's `path:` key inlines the script file into the pbxproj at generation time — the current spec avoids it (the phase references Scripts/embed-core.sh by path, so script edits apply immediately; only project.yml changes need `xcodegen generate` + committing the regenerated .xcodeproj). The shared scheme comes from the target's `scheme: {}` (a top-level `schemes:` entry with a targets LIST is a decode error; the dict form works too).

---

## Section 1 — Codebase survey (facts, with citations)

All paths below are relative to `/Users/orion/PersonalDev/BookLibConnect/`.

### 1.1 What the app is

Book Lib Connect v0.14.1 (`src/InnoSetup/BookLibConnect setup.iss`, `README.md`): a standalone Audible audiobook downloader/decrypter. It signs in via the system web browser (Amazon OAuth 2.0 with PKCE, device-grant style) to register a *device* — the app never sees credentials. It lists the user's Audible library, downloads books as encrypted `.aaxc` files, decrypts them to `.m4b` using account- and book-specific keys fetched from the Audible license server, and optionally exports `.aax` files plus metadata JSON for the companion tool AAX AudioConverter.

Per-book state machine (persisted in SQLite): `unknown → remote → license_granted → downloading → local_locked → unlocking → local_unlocked → converting → exported / converted`, plus error states (`license_denied`, `download_error`, `unlocking_failed`, `conversion_error`, `*_unknown`). Defined in `src/BooksDatabase.core/enums.cs` (`EConversionState`).

### 1.2 UI framework: WinForms (confirmed)

- `src/Connect.app.gui.core/Connect.app.gui.core.csproj`: `<OutputType>WinExe</OutputType>`, `<TargetFramework>net8.0-windows7.0</TargetFramework>`, `<UseWindowsForms>true</UseWindowsForms>`.
- All UI projects use `System.Windows.Forms` (e.g. `src/Connect.app.gui.core/Program.cs` uses `Application.Run(new MainForm())`, `[STAThread]`; `MainForm : Form`; `Form.Designer.cs` files throughout).
- No WPF anywhere (no `<UseWPF>`, no PresentationFramework references).

### 1.3 Solution / project structure and purpose

Solution: `src/AaxAudioConverter 2.x.sln` (legacy name; contains 14 projects + an InnoSetup solution folder). ~28,410 LOC of C# total (excluding `obj/`). Target framework: `net8.0` for libraries, `net8.0-windows7.0` for WinForms projects.

| Project | Files / LOC | Purpose | Key files |
|---|---|---|---|
| **Connect.lib.core** | 23 / 5,096 | **Core business logic** (the heart of the port). | See 1.4 |
| **BooksDatabase.core** | 18 / 6,516 | EF Core 9 + SQLite book database: entities, DbContext, 5 migrations + model snapshot. | `BooksDbContext.cs`, `Entities.cs`, `enums.cs`, `AudioQuality.cs`, `Migrations/*.cs` |
| **AuxLib.core** | 30 / 3,660 | General utilities: `ApplEnv` (paths), `SettingsManager`, `Logging`, `SymmetricEncryptor` (AES+HMAC), `ShellExecute`, extensions, type converters, sync-context helpers. | `ApplEnv.cs`, `SymmetricEncryptor.cs`, `SettingsManager.cs`, `Logging.cs`, `ExtensionsVarious.cs`, `ShellExecute.cs` |
| **Connect.ui.lib.core** | 23 / 4,439 | WinForms UI library: library browser, download/convert grid, profile management forms. | `BookLibForm.cs`, `ConvertDGVControl.cs`, `ManageProfilesForm.cs`, `NewProfileForm.cs`, `AccountAliasForm.cs`, `*DataSource*.cs` |
| **Connect.app.gui.core** | 21 / 2,419 | WinForms app: entry point, main form, setup wizard, about/wait forms, settings classes, progress processing. | `Program.cs`, `MainForm.cs`, `WizStep*.cs`, `AppSettings.cs`, `UserSettings.cs`, `ConversionContext.cs`, `ProgressProcessor.cs` |
| **AuxWin.lib.core** | 10 / 1,331 | WinForms helpers: wizard control, system menu (P/Invoke), sortable binding lists, control extensions. | `SimpleWizard.cs`, `SystemMenu.cs`, `SortableBindingList*.cs` |
| **AuxWin.DialogBox.core** | 5 / 1,321 | Custom WinForms dialog with Win32 message hooks. | `DialogBox.cs`, `CbtHook.cs`, `WindowsHook.cs`, `Win32API.cs` (P/Invoke user32) |
| **PropGridLib.core** | 6 / 866 | WinForms property-grid extension library. | `PropertyGridExtension.cs`, `BasePropertyGridAdapter.cs` |
| **TreeDecomposition.core** | 8 / 871 | Reflection-based object dump/description used for settings logging (`UserSettings.Dump(...)` in `MainForm.cs`). | `TreeDecomposition.cs`, `TypeExtension.cs` |
| **CommonUtil.lib.core** | 8 / 656 | `FileEx.Copy` (uses Win32 file I/O!), `OnlineUpdate` (Windows updater), `ThreadProgress`, `LogTmpFileMaintenance`, `Settings` (update settings), records. | `FileEx.cs`, `OnlineUpdate.cs`, `ThreadProgress.cs`, `Records.cs` |
| **Audible.json.core** | 5 / 410 | Audible API JSON DTOs + `Serialization<T>` base (System.Text.Json). | `LibraryResponse.cs`, `LicenseResponse.cs`, `RegistrationResponse.cs`, `Voucher.cs`, `Serialization.cs` |
| **AuxWin32Lib.core** | 2 / 437 | Windows-only: `WinFileIO` (kernel32 CreateFile/ReadFile/WriteFile P/Invoke), `FileAssociations` (HKCU registry + SHChangeNotify). | `Win32FileIO.cs`, `FileAssociation.cs` |
| **SystemMgmt.core** | 2 / 340 | WMI hardware IDs (CPU ID, motherboard info) used for config-encryption token. | `HardwareId.cs`, `MotherboardInfo.cs` |
| **CommonTypes.lib.core** | 2 / 48 | `ERegion` enum, `IBookMeta`/`IAudioQuality` interfaces. | `Enums.cs`, `Interfaces.cs` |
| **InnoSetup/** | — | Windows installer script (`BookLibConnect setup.iss`). Not code. | — |

Dependency graph (from csproj files): `Connect.app.gui.core` → {AuxLib, CommonTypes, Connect.lib, Connect.ui.lib, SystemMgmt, TreeDecomposition}; `Connect.lib.core` → {Audible.json, AuxLib, BooksDatabase, CommonTypes, CommonUtil, SystemMgmt, TreeDecomposition}; `Connect.ui.lib.core` → {AuxLib, AuxWin.lib, BooksDatabase, Connect.lib, PropGridLib}; `CommonUtil.lib.core` → {AuxLib, AuxWin32Lib, TreeDecomposition}; `BooksDatabase.core` → {AuxLib, CommonTypes}; `AuxWin32Lib.core` → {SystemMgmt}; `Audible.json.core`/`TreeDecomposition.core` → {AuxLib}; `AuxWin.lib.core` → {AuxLib, AuxWin.DialogBox, AuxWin32Lib}.

### 1.4 Where the business logic lives (precise file map)

All under `src/Connect.lib.core/` unless noted:

- **Audible API client:** `AudibleApi.cs` (710 lines) — library fetch (`GetLibraryAsync`, paged `/1.0/library` with `purchased_after`), account info, product info (`/1.0/catalog/products/{asin}`), download license (`POST /1.0/content/{asin}/licenserequest`), **license decryption** (`decryptLicense`: AES-CBC/no-padding, key+IV = first/second 16 bytes of SHA256(deviceType+serial+accountId+asin), then voucher JSON), **request signing** (`makeRequestSignatureAsync`/`sign`: RSA-SHA256/PKCS1 over `method\nurl\ntime\ncontent\nadpToken`, headers `x-adp-token`, `x-adp-alg: SHA256withRSA:1.0`, `x-adp-signature`; time rounded down to 10-minute buckets), **download** (`DownloadAsync`, iPhone Audible user-agent `Audible/671 CFNetwork/1240.0.4 Darwin/20.6.0`), **decrypt** (`DecryptAsync`, via AAXClean `AaxFile`/`SetDecryptionKey`/`ConvertToMp4aAsync`, adds `_Mono`/`_Stereo` suffix), cover-image download, persistent-state helpers.
- **Auth / device registration:** `Login.cs` (`AudibleLogin`: `BuildAuthUri` — Amazon/Audible `ap/signin` URL with OAuth PKCE params, device serial = 40 random alphanumeric chars, `buildClientId` = hex of `serial#A2CZJZGLK2JJVM`, code verifier/challenge SHA-256 URL-safe base64; `ParseExternalResponse`), `Authorize.cs` (`RegisterAsync` → `POST /auth/register` with iPhone device emulation body; `DeregisterAsync`; `RefreshTokenAsync` → `POST /auth/token`; `updateProfile` parses `RegistrationResponse` — bearer token, `mac_dms.device_private_key`, `mac_dms.adp_token`, cookies; `Configuration` read/write with optional encryption), `Profile.cs` (`Profile`, `Authorization`, `TokenBearer`, `DeviceInfo`, `CustomerInfo`, `Configuration` class — config JSON at `ApplEnv.LocalApplDirectory/config/Configuration.json`, AES-encrypted via `SymmetricEncryptor` when `EncryptConfiguration`).
- **Orchestration:** `AudibleClient.cs` — wires login/authorize/library together; `getConfigurationToken` builds the config-encryption token from `ROT13(Environment.UserName)` + WMI CPU ID + motherboard ID (`HardwareId`/`MotherboardInfo` in `src/SystemMgmt.core/`).
- **Download/decrypt pipeline:** `DownloadDecryptJob.cs` — per-conversion license→download→decrypt→convert flow, throttled decrypt semaphore (`MaxDecrypts = 1`), state checks against files on disk, `Settings.MultiPartDownload` handling.
- **Export:** `AaxExporter.cs` — copies decrypted `.m4b` → `.aax`, writes `content_metadata_{asin}.json`, `{asin}.json`, `series_titles_{asin}.json` (shapes from `src/Audible.json.core/`).
- **Book library / storage:** `BookLibrary.cs` (1,202 lines) — all EF Core logic: add/remove books, components, series, authors/narrators (with pseudo-ASINs), genres/ladders/rungs, codecs, chapters (`addChapters`, flattening, sorting), license persistence (`UpdateLicenseAndChapters`), file-state reconciliation (`CheckUpdateFilesAndState`), download filename construction (`setDownloadFilenameAndCodec`: `{title20}_{asin}_LC[_{bitrate}[_{samplerate}]]`).
- **Settings/config persistence:** `Settings.cs` (interfaces + `ConfigSettings`/`DownloadSettings`/`ExportSettings`), `src/AuxLib.core/SettingsManager.cs` (JSON files: `appsettings.json` next to app, `usersettings.json` in `ApplEnv.SettingsDirectory`), `src/Connect.app.gui.core/UserSettings.cs` + `AppSettings.cs`, `src/CommonUtil.lib.core/Settings.cs` (update settings).
- **Support:** `HttpClientEx.cs` (HttpClient + CookieContainer, no auto-redirect), `ExtensionsVarious.cs` (JSON compact/validate/extract, temp-file writers, HTML formatting via HtmlAgilityPack, profile/key extensions), `Records.cs` (`ProfileKey`, `ProfileId`, `Callbacks`, `RegisterResult`, …), `Delegates.cs`, `Interfaces.cs` (`IAudibleApi`, `IProfile`, `IBookLibrary`, …), `Localization.cs` (region → domain/marketplace-id table), `Anonymizer.cs`, `ConsoleExternalLoginCallback.cs` (console paste-URL login; unused by the GUI), `enums.cs`, `ReducedChoicesDownloadQuality.cs`.
- **File extensions** (from `src/Connect.lib.core/Properties/Resources.resx`): encrypted `.aaxc`, decrypted `.m4b`, exported `.aax`.
- **DB schema:** `src/BooksDatabase.core/BooksDbContext.cs` (SQLite, `data/audiobooks.db` under `ApplEnv.LocalApplDirectory`; startup: pending-migration check, backup, `MigrateAsync`, VACUUM; `BookDbContextLazyLoad` enables EF lazy-loading proxies), `Entities.cs` (Book, Author, Narrator, Component, Series, SeriesBook, Conversion, Genre, Ladder, Rung, Codec, Chapter, ChapterInfo, Account, PseudoAsin), `Migrations/` (5 migrations: InitialCreate, SeriesSeq, ChapterTree, NullableDeleted, DownloadQuality + snapshot).

### 1.5 NuGet dependencies and Native-AOT risk flags

| Package | Version | Used by | AOT / macOS risk |
|---|---|---|---|
| **AAXClean** | 3.1.0 | Connect.lib.core (`AudibleApi.DecryptAsync`) | Pure managed (nuspec shows no runtime deps). Decrypt/MP4-mux library. **Risk: medium** — verify no reflection/IL Emit inside before AOT publish; no known native deps. |
| **Microsoft.EntityFrameworkCore.Sqlite / .Design / .Tools** | 9.0.21 | BooksDatabase.core, Connect.app.gui.core | **Risk: HIGH.** EF Core is not Native-AOT compatible (runtime expression compilation for LINQ; reflection-heavy model building). Not officially supported under `PublishAot`. |
| **Microsoft.EntityFrameworkCore.Proxies** | 9.0.21 | BooksDatabase.core (`BookDbContextLazyLoad` → Castle.Core 5.2.1 dynamic proxies, `InternalsVisibleTo("DynamicProxyGenAssembly2")`) | **Risk: CRITICAL.** Castle dynamic proxy generation is fundamentally incompatible with Native AOT. Must be removed or replaced. |
| **HtmlAgilityPack** | 1.13.1 | Connect.lib.core — but ONLY used by `HtmlExtensions.FormatLineBreaks` (`ExtensionsVarious.cs`), whose only caller is `BookLibForm.cs` (UI). | Risk: low-medium (some reflection). **Can be dropped from the ported core entirely** — SwiftUI can format summaries natively. |
| **System.Drawing.Common** | 10.0.13 | AuxLib.core (`ExImage.FindImageFormat` uses `System.Drawing.Bitmap`), referenced by Connect.lib.core (no direct `using System.Drawing` found there — likely transitive leftover). | **Risk: HIGH on macOS** — System.Drawing.Common throws `PlatformNotSupportedException` on non-Windows since .NET 6. Only real use is image-format sniffing → replace with magic-byte detection (trivial). |
| **System.Management** | 10.0.13 | SystemMgmt.core (WMI: `Win32_processor`, `Win32_BaseBoard`, …) | **Windows-only.** Needs macOS replacement (IOPlatformUUID via IOKit/`ioreg`) or removal. Used only for the config-encryption hardware token (`AudibleClient.getConfigurationToken`). |
| **Microsoft.Win32.Registry** | 5.0.0 | AuxWin32Lib.core (`FileAssociation.cs`) | **Windows-only.** `FileAssociations` has NO callers outside its own file in this repo (verified by grep) → dead code, drop. |

Built-in (no package) APIs with notes: `System.Web.HttpUtility` (`Profile.cs`, `ExtensionsVarious.cs` — fine cross-platform/AOT), `System.Text.Json` reflection-based usage (`Serialization.cs`, `SettingsManager`, `Configuration`) — works under AOT for statically-reachable types but should move to source-generated `JsonSerializerContext` where trimming bites; `RegexOptions.Compiled` (`BookLibrary.cs` `_regexSeries`, `OnlineUpdate.cs`) — no-op/unsupported in AOT, drop the flag; `RandomNumberGenerator.GetString` (`Login.cs`) — fine; `Process.Start` + `UseShellExecute` (`ShellExecute.cs`, `OnlineUpdate.cs`) — works on macOS via LaunchServices but verify.

### 1.6 Windows-specific code inventory (needs macOS equivalent or removal)

| Location | What | Port disposition |
|---|---|---|
| `src/SystemMgmt.core/HardwareId.cs`, `MotherboardInfo.cs` | WMI CPU/motherboard IDs for config-encryption token | Replace with macOS hardware ID (IOPlatformUUID) — Open Question Q2 |
| `src/AuxWin32Lib.core/Win32FileIO.cs` | kernel32 CreateFile/ReadFile/WriteFile P/Invoke; used by `CommonUtil.lib.core/FileEx.cs` (`FileEx.Copy`) | Replace with managed `FileStream` copy preserving progress/cancel semantics |
| `src/AuxWin32Lib.core/FileAssociation.cs` | HKCU registry file associations + SHChangeNotify | **Dead code** (no callers) — drop |
| `src/AuxLib.core/ExtensionsVarious.cs` `ExUnc.AsUncIfLong/AsUnc/StripUnc` | Windows long-path UNC hack; called from `AudibleApi.cs`, `DownloadDecryptJob.cs`, `AaxExporter.cs`, `BookLibrary.cs` | No-op on macOS (return path unchanged) — keep call sites for fidelity |
| `src/AuxLib.core/ExtensionsVarious.cs` `ExImage.FindImageFormat` | System.Drawing.Bitmap | Replace with magic-byte sniffing (JPEG/PNG/GIF/BMP/TIFF headers) |
| `src/AuxLib.core/ApplEnv.cs` | `Environment.SpecialFolder.LocalApplicationData` (= `%LOCALAPPDATA%` on Win, `~/.config` on macOS .NET), `Assembly.GetEntryAssembly()` + assembly attributes (broken under Native AOT — returns null) | Keep SpecialFolder mapping (data dir becomes `~/.config/...`; Open Question Q3); hardcode app name/version constants instead of entry-assembly reflection |
| `src/AuxLib.core/ShellExecute.cs` | `Process.Start(UseShellExecute=true)` to open URLs/files | Works on macOS (`open`); keep; SwiftUI app will also use `NSWorkspace` directly |
| `src/CommonUtil.lib.core/OnlineUpdate.cs` | Downloads `BookLibConnect-…-Setup.exe` from GitHub raw `res/Setup.json`, MD5 check, `Process.Start` installer | **Windows-only updater — drop from port** (Open Question Q5); also uses `%USERPROFILE%\Downloads` |
| `src/CommonUtil.lib.core/LogTmpFileMaintenance.cs` | Portable (temp-log cleanup) | Keep |
| All WinForms projects (Connect.app.gui.core, Connect.ui.lib.core, AuxWin.lib.core, AuxWin.DialogBox.core, PropGridLib.core) | UI | Replaced by SwiftUI; AuxWin.DialogBox/AuxWin.lib/PropGridLib not ported at all |
| `src/InnoSetup/` | Windows installer | N/A on macOS (app bundling handled by Xcode) |
| `MainForm.cs` `setDirDialog` | `FolderBrowserDialog`, `SpecialFolder.MyMusic` defaults | SwiftUI `NSOpenPanel`; Music-folder default maps fine |
| `NewProfileForm.cs:158` | `ShellExecute.File(LoginUrl)` — browser login launch | SwiftUI `NSWorkspace.shared.open(url)` |

### 1.7 Test inventory: **NONE EXIST**

- No test projects in the solution or on disk (`find` for `*test*` → nothing).
- No `[TestClass]`/`[TestMethod]`/`[Fact]`/`[Theory]`/xUnit/NUnit/MSTest references anywhere in `src/` (grep → no matches).
- Evidence tests once existed elsewhere: `src/Connect.lib.core/InternalsVisible.cs` has `[assembly: InternalsVisibleTo("audiamus.connect.test.core")]` and `src/Connect.ui.lib.core/InternalsVisible.cs` has `InternalsVisibleTo("BookLibConnect.FormsTest")`, and several methods are commented `// internal instead of private for testing only` (`AudibleApi`? — actually `Login.cs`, `Authorize.cs`, `AaxExporter.cs`, `BookLibrary.cs`). But the test projects are not in this repo.
- **Consequence:** nothing to port to XCTest. The plan instead creates a NEW xUnit fidelity-test project (Task 12) against ported pure logic, using hand-built JSON/crypto fixtures. XCTest porting is explicitly out of scope.

### 1.8 Toolchain status (verified on this machine, 2026-12-12)

- `dotnet --list-sdks`: **8.0.420, 9.0.305, 10.0.404, 11.0.100** → .NET 11 SDK IS installed (at `/usr/local/share/dotnet`). Runtimes 11.0.0 present.
- `swift --version`: Apple Swift **6.4.2** (swiftlang-6.4.2.1.9), target arm64-apple-macosx27.2.0.
- `xcodebuild -version`: **Xcode 27.2** (Build 27B52).
- `sw_vers`: macOS **27.2.1** (26B131), arm64 (Apple Silicon).
- NuGet cache (`~/.nuget/packages`) is populated but does NOT contain AAXClean/EF Core 9.0.21 — first build will restore from nuget.org (network required).

### 1.9 Target repo state (verified)

`/Users/orion/PersonalDev/MacBookLibConnect`: git repo on branch `main`, clean, contains only `.gitignore` (Xcode/Swift-oriented: `xcuserdata/`, `build/`, `DerivedData/`, `*.ipa`, etc.). No commits yet beyond initial state. Nothing else exists.

---

## Section 2 — Target architecture

### 2.1 Repository layout

```
/Users/orion/PersonalDev/MacBookLibConnect/
  plan.md                          ← this file (resume mechanism)
  .gitignore                       (existing)
  src/
    MacBookLibConnect.sln
    global.json                    (pin SDK to 11.0.1xx)
    Directory.Build.props          (LangVersion, nullable, common props)
    Core/
      MacBookLibConnect.Core/            ← the ONE cross-platform core class library (net11.0)
        MacBookLibConnect.Core.csproj
        AudibleJson/                     ← port of Audible.json.core   (namespace core.audiamus.adb.json kept)
        CommonTypes/                     ← port of CommonTypes.lib.core (namespace core.audiamus.common kept)
        AuxLib/                          ← port of AuxLib.core cross-platform subset (namespace core.audiamus.aux kept)
        TreeDecomposition/               ← port of TreeDecomposition.core (namespace core.core.audiamus.aux.diagn kept)
        SystemMgmt/                      ← macOS replacement for SystemMgmt.core (namespace core.audiamus.sysmgmt kept)
        BooksDatabase/                   ← port of BooksDatabase.core (namespace core.audiamus.booksdb kept)
        CommonUtil/                      ← port of CommonUtil.lib.core minus OnlineUpdate/WinFileIO (namespace core.audiamus.util kept)
        ConnectLib/                      ← port of Connect.lib.core (namespace core.audiamus.connect kept)
        Interop/                         ← NEW: C-ABI facade for Swift (namespace MacBookLibConnect.Interop)
        Resources/                       ← file-extension constants etc. (replaces Properties/Resources.resx usage in core)
      MacBookLibConnect.Core.Tests/      ← NEW xUnit fidelity tests (net11.0, not AOT)
  macos/
    MacBookLibConnect.xcodeproj (or .xcworkspace + Package.swift)   ← SwiftUI app target
    MacBookLibConnect/                  ← Swift sources, Info.plist, Assets
    Interop/
      include/mblc.h                    ← hand-written C header for the exported API
      module.modulemap                  ← Swift-visible module "MBLC"
```

### 2.2 Project mapping (original → new)

| Original project | New home | Notes |
|---|---|---|
| Audible.json.core | `Core/MacBookLibConnect.Core/AudibleJson/` | Direct port; add source-generated `JsonSerializerContext` |
| CommonTypes.lib.core | `…/CommonTypes/` | Direct port |
| AuxLib.core | `…/AuxLib/` | Port cross-platform subset only; drop nothing UI-ish exists there; replace `ExImage` Bitmap use; adapt `ApplEnv` for AOT (no entry-assembly reflection) |
| TreeDecomposition.core | `…/TreeDecomposition/` | Port (reflection over known types; used by settings dump logging). If AOT publish problems arise, restrict to `Dump` paths actually used |
| SystemMgmt.core | `…/SystemMgmt/` | **Reimplement** for macOS: `HardwareId.GetCpuId()`/`GetMotherboardId()` → IOPlatformUUID-based (Q2). Keep the same static API surface used by `AudibleClient.getConfigurationToken` |
| BooksDatabase.core | `…/BooksDatabase/` | Entities/enums/AudioQuality ported as POCOs; **data access replaced** (Q1): hand-rolled repository over `Microsoft.Data.Sqlite` reproducing the exact schema from `Migrations/`; no EF Core, no proxies, no lazy loading |
| CommonUtil.lib.core | `…/CommonUtil/` | Port FileEx (managed FileStream), ThreadProgress, LogTmpFileMaintenance, Records, ToStringConverters, Settings; **drop OnlineUpdate** (Q5) |
| Connect.lib.core | `…/ConnectLib/` | The bulk of the port, file-by-file (see Section 1.4). `ConsoleExternalLoginCallback` ported but unused (Q8). HtmlAgilityPack dependency dropped |
| Connect.app.gui.core, Connect.ui.lib.core, AuxWin.lib.core, AuxWin.DialogBox.core, PropGridLib.core | NOT ported | Replaced by SwiftUI app |
| AuxWin32Lib.core | NOT ported | WinFileIO → managed copy; FileAssociation → dead code |
| InnoSetup | NOT ported | Xcode app bundle instead |

**Naming convention inside Core:** keep the original namespaces (`core.audiamus.*`) and original file names, so every ported file can be diffed 1:1 against the original. New code (Interop, SQLite repositories) uses `MacBookLibConnect.*` namespaces. Assembly name: `MacBookLibConnect.Core`.

### 2.3 Swift ↔ core interop (recommended approach)

**Publish model:** `MacBookLibConnect.Core` publishes as a Native-AOT shared library for `osx-arm64` (and optionally `osx-x64`):
`dotnet publish src/Core/MacBookLibConnect.Core -c Release -r osx-arm64 -p:PublishAot=true -p:NativeLib=Shared` → `libMacBookLibConnect.Core.dylib` (the assembly name keeps its dot — corrected 2026-12-12 per the Task 10 Verify gate; the artifact was previously mis-recorded here as `libMacBookLibConnectCore.dylib`) (+ `MacBookLibConnect.Core.h` is NOT auto-generated; we hand-write the header).

**C-ABI facade (`Core/Interop/MblcApi.cs`):** a static class of `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]` methods with a deliberately simple, synchronous, handle-based contract (no async Task across the boundary):

- `mblc_init(const char* dataDir, int logLevel)` — one-time setup.
- `mblc_settings_*` — get/set user settings (download dir, export dir, quality, toggles) as UTF-8 strings/bools; `mblc_settings_save()`.
- `mblc_login_begin(region, withPreAmazonUsername)` → returns auth URL string (caller opens browser); `mblc_login_complete(pastedUrl)` → status code; `mblc_profiles_list()` → array of profile descriptors; `mblc_profile_select/remove/...`.
- `mblc_library_sync(profileId, resync)` → starts background operation, returns op handle; `mblc_books_count(profileId)`; `mblc_book_at(profileId, index)` → book descriptor struct (asin, title, author, state, size, runtime…); `mblc_book_components(...)`.
- `mblc_convert_start(profileId, asins[], quality, multiPart, keepEncrypted)` → op handle; `mblc_convert_cancel(handle)`.
- **Events/progress:** single callback registration `mblc_set_event_callback(void (*cb)(const MblcEvent*, void*), void* userData)`. Core fires events (state change, progress per item, log line, completion) from worker threads; the Swift side marshals to the main actor. All core→C strings are `malloc`'d UTF-8 with a matching `mblc_string_free()`; the header documents ownership.
- Error handling: every call returns an `int` status enum (`MBLC_OK`, `MBLC_ERR_*`); `mblc_last_error()` for details.

**Swift consumption:** Xcode project with an `Interop/` folder containing `include/mblc.h` + `module.modulemap` (module name `MBLC`), dylib embedded via a "Copy Native Library" build phase that (re)runs the `dotnet publish` command and copies the dylib + dSYM into the app bundle (`Contents/MacOS` or bundle root, `@rpath`-loaded). Swift wraps the C API in a thin `CoreBridge` actor/@ObservableObject layer exposing async Swift APIs (e.g. `func syncLibrary(...) async throws`) built on the callback/queue events.

Alternatives considered and rejected: (a) C++/CLI-style or COM — N/A; (b) generating bindings via P/Invoke only in reverse — doesn't help Swift; (c) running the core as a sidecar process with JSON-RPC/stdin — heavier, loses in-process AAXClean; keep as fallback if the in-process dylib proves problematic.

### 2.4 Acceptance bar (no Audible credentials available)

Fidelity of ported logic is verified by: (1) everything compiles (normal build + `PublishAot` publish), (2) the new xUnit fidelity tests pass (crypto, PKCE, JSON DTO round-trips, license-voucher decryption against synthetic fixtures, chapter-tree/filename/state logic), (3) line-level review against the original files (each ported file's header comment cites the original path). End-to-end runs against the live service are explicitly out of scope; the auth/device-registration flow is ported faithfully and exercised only via unit tests of its pure parts (URL building, client-id, body construction, response parsing against fixture JSON).

---

## Section 3 — Task breakdown

Rules for every task: work only in `/Users/orion/PersonalDev/MacBookLibConnect`; never modify `/Users/orion/PersonalDev/BookLibConnect` (read-only reference); keep original namespaces/file names in Core; each ported file gets a header comment `// Ported from <original path> — <deviations>`; finish by updating Section 4 of this file (tick the checkbox, rewrite "Current state / next step") and committing. **Verify gate (supervisor, after every task):** once a task agent hands back, the supervisor launches a temporary **Verify** subagent (Task 17) that re-runs build + tests + Native-AOT publish and fixes any issues it finds before the next task launches — so every task starts from a green, AOT-clean baseline. **Gate-integrity note (2026-12-12, Task 10 Verify gate):** until Task 11 adds the `[UnmanagedCallersOnly]` C-ABI facade, the core has NO AOT roots, so Native-AOT strips all managed code and the "0 IL warnings" publish measures the ~1.04 MiB runtime *baseline* (an empty library is within 16 bytes of it) — it has been passing vacuously since Task 7a. The Task 10 Verify gate proved the port is *genuinely* AOT-clean via a rooted control probe (a `[UnmanagedCallersOnly]` entry point reaching AudibleClient→AudibleApi→DecryptAsync + direct AAXClean use: dylib 10.8 MB, 121k dSYM symbols, still 0 IL warnings). **From Task 11 on, the `mblc_*` exports are real roots, so the publish is non-vacuous — every Verify gate must additionally confirm the dylib exports the `mblc_*` symbols (`nm -gU`) and is not a stripped baseline.**

**Task 1 — Scaffold the C# core solution.**
Create `src/MacBookLibConnect.sln`, `src/global.json` (sdk version `11.0.100`, rollForward latestFeature), `src/Directory.Build.props` (net11.0 defaults, `LangVersion` latest, `Nullable` enable), and `src/Core/MacBookLibConnect.Core/MacBookLibConnect.Core.csproj` (class library, `TargetFramework=net11.0`, `AllowUnsafeBlocks` false initially) with the folder skeleton from Section 2.1 and one placeholder file per folder. Add `src/Core/MacBookLibConnect.Core.Tests/` xUnit project referencing Core (skip building tests content for now).
*Touches:* new files under `src/` only.
*Acceptance:* `dotnet build src/MacBookLibConnect.sln` succeeds; plan.md tracker updated.

**Task 2 — Port CommonTypes.lib.core + Audible.json.core.**
Copy `src/CommonTypes.lib.core/{Enums.cs,Interfaces.cs}` and all 5 files of `src/Audible.json.core/` into the corresponding Core folders, namespaces unchanged. Replace reflection-based `Serialization<T>` usage with source-generated `JsonSerializerContext`s where the original used `JsonExtensions.Options` (keep the same options semantics: indented writes, comment/trailing-comma tolerance, string enums, relaxed escaping, ignore-null). Add the file-extension constants (`EncryptedFileExt=".aaxc"`, `DecryptedFileExt=".m4b"`, `ExportedFileExt=".aax"`, from `src/Connect.lib.core/Properties/Resources.resx`) as a small `Core/Resources/FileExts.cs`.
*Touches:* `Core/CommonTypes/`, `Core/AudibleJson/`, `Core/Resources/`.
*Acceptance:* build succeeds; a throwaway compile-time check (or test stub added in Task 12's project) deserializes a trivial LibraryResponse fixture. Tracker updated.

**Task 3 — Port AuxLib.core (cross-platform subset).**
Port from `src/AuxLib.core/`: `ApplEnv.cs` (adapt: hardcode `ApplName="MacBookLibConnect"`, company "audiamus", version constants; keep `LocalApplDirectory` = LocalApplicationData-based path per Q3 default; drop entry-assembly reflection), `Logging.cs`, `LogGuard.cs`, `SymmetricEncryptor.cs` (verbatim — pure BCL crypto), `JsonSerialization.cs`, `ExtensionsVarious.cs` (verbatim EXCEPT `ExImage.FindImageFormat` → magic-byte implementation returning the same extensions `.jpg/.png/.gif/.bmp/.tif`; keep `ExUnc` but make `AsUncIfLong/AsUnc/StripUnc/IsUnc` no-ops on macOS via `OperatingSystem.IsWindows()` guards), `SettingsManager.cs`, `ShellExecute.cs`, `ArgParser.cs`, `ResourceGuard.cs`, `ResourceManagerEx.cs`, `TimeUtil.cs`, `crc.cs`, `Singleton.cs`, `Temp.cs`, `InteractionCallback.cs`/`IInteractionCallback.cs`/`InteractionMessage.cs`, `ExtensionsSyncContext.cs`, `AffineSynchronizationContext.cs`, `Interfaces.cs`, `EnumUtil.cs` + the enum/boolean TypeConverters only if still referenced by ported code (check; likely drop `ChainPunctuation`, `BooleanYesNoConverter`, `EnumChainTypeConverter` if UI-only), `ProcessHost.cs`/`ProcessList.cs` (keep, they're portable), `BigEndianReader.cs` if referenced. Do NOT port the `System.Drawing.Common` package reference.
*Touches:* `Core/AuxLib/`, Core csproj (package refs).
*Acceptance:* build succeeds; `SymmetricEncryptor` round-trip compiles (real test in Task 12). Tracker updated.

**Task 4 — macOS platform services (SystemMgmt replacement + path/hardware decisions).**
Create `Core/SystemMgmt/HardwareId.cs` keeping the original static API (`GetCpuId()`, `GetDiskId()`, `GetMotherboardId()`) but implemented for macOS: read `IOPlatformUUID` via IOKit (`IOPSCopySystemInfo`-style P/Invoke or `ioreg -rd1 -c IOPlatformExpertDevice` parsed) — implementation choice documented in the file header; `GetDiskId()` may return the boot-volume UUID. Keep namespace `core.audiamus.sysmgmt`. Remove the `System.Management` dependency. Port `MotherboardInfo.PNPDeviceID` fallback as an empty string (or IOPlatformExpertDevice "platform-uid") since WMI has no macOS equivalent — document deviation.
*Touches:* `Core/SystemMgmt/`; Core csproj.
*Acceptance:* build succeeds; a temporary console check (deleted afterwards, or kept as an xUnit test) prints a non-empty UUID on this machine. Tracker updated. (Q2 default: IOPlatformUUID; if a human decides otherwise before this task runs, follow that decision.)

**Task 5 — Port TreeDecomposition.core + CommonUtil.lib.core.**
Port all of `src/TreeDecomposition.core/` (8 files, reflection over public properties — verify it compiles for AOT later; it's only used for settings-dump logging). Port from `src/CommonUtil.lib.core/`: `ThreadProgress.cs`, `Records.cs` (ProgressMessage etc.), `LogTmpFileMaintenance.cs`, `ToStringConverters.cs`, `Settings.cs` (update-settings types can be dropped if OnlineUpdate is dropped per Q5 — default: drop `Settings.cs`/`enums.cs` update types together with OnlineUpdate), `FileEx.cs` — reimplement `FileEx.Copy` with managed `FileStream` + 10 MB buffer preserving the same progress-report cadence (50 ms) and cancellation semantics; delete the `WinFileIO` dependency. Do NOT port `OnlineUpdate.cs` (Q5 default: drop).
*Touches:* `Core/TreeDecomposition/`, `Core/CommonUtil/`.
*Acceptance:* build succeeds; `FileEx.Copy` copies a temp file correctly in a scratch check. Tracker updated.

**Task 6 — Port BooksDatabase.core (Q1 RESOLVED 2026-12-12 — user approved the hand-rolled SQLite approach below; no longer blocked).**
Default approach (requires human OK of Q1 before executing): port `Entities.cs`, `enums.cs`, `AudioQuality.cs`, `Extensions.cs` as POCOs/enums (keep namespaces `core.audiamus.booksdb` / `.ex`). Drop EF Core entirely. Implement a hand-rolled data-access layer `Core/BooksDatabase/Sqlite/` over `Microsoft.Data.Sqlite` (add package `Microsoft.Data.Sqlite` 9.x-or-newer compatible with net11) that: (a) creates the exact schema produced by the 5 EF migrations — extract DDL from `src/BooksDatabase.core/Migrations/2022*.cs` and `BookDbContextModelSnapshot.cs` (table names, columns, FKs, unique indexes as declared in `BooksDbContext.OnModelCreating`), including an `__EFMigrationsHistory`-compatible table so the schema matches the original DB file layout; (b) provides repository operations matching every EF call site in `BookLibrary.cs` (Include-equivalents become explicit joins/second queries; lazy loading is replaced by eager loading in the repository — `BookLibrary.cs` call sites must be adapted accordingly and the deviation documented); (c) keeps `BookDbContext.StartupAsync`-equivalent behavior: pending-migration detection (schema-version row), backup of previous DB file, VACUUM after migrate.
*Touches:* `Core/BooksDatabase/`; Core csproj (add Microsoft.Data.Sqlite; remove any EF refs — there are none yet).
*Acceptance:* build succeeds; scratch program creates the DB in a temp dir, inserts/queries a Book+Conversion+Chapter tree, and the generated SQL schema matches the migration DDL (eyeball diff recorded in the task's commit message). Tracker updated. **If Q1 is answered "keep EF Core", STOP and escalate — Native AOT and EF Core are mutually exclusive; the supervisor must renegotiate the architecture.**

**Task 7 — Port Connect.lib.core part 1: glue, settings, HTTP, anonymizer, locale.**
Port from `src/Connect.lib.core/`: `Settings.cs` (all settings classes/interfaces), `Records.cs`, `Delegates.cs`, `Interfaces.cs`, `enums.cs`, `ReducedChoicesDownloadQuality.cs`, `Localization.cs`, `Anonymizer.cs`, `HttpClientEx.cs`, `ExtensionsLogging.cs`, `ExtensionsVarious.cs` (drop `HtmlExtensions`/HtmlAgilityPack usage; keep JSON compact/validate/extract, FileExtensions temp writers, HTTP header/cookie logging helpers, profile/key extensions; `AsUncIfLong` call sites keep working via Task 3 no-ops). Add `InternalsVisibleTo("MacBookLibConnect.Core.Tests")` alongside the existing test-assembly entries (keep originals for fidelity). **Also port `AccountAlias.cs`** (plan gap found 2026-12-12 — `AccountAliasContext`/`ProfileAliasKey` are required by `Interfaces.cs`/`Records.cs`/`ExtensionsVarious.cs`). **Widening deviation (supervisor, 2026-12-12):** the three extension methods in `ExtensionsVarious.cs` whose parameters are concrete `BookLibrary` (`GetAccountAlias`, `GetAccountAliasContext`, `CreateAliasKey`) take `IBookLibrary` instead, and `GetAccountId(IProfile, bool)` + `SetAccountAlias(AccountAliasContext)` are added to `IBookLibrary` in `Interfaces.cs` (additive; `BookLibrary` already implements both publicly) — so this task compiles standalone ahead of Task 9's `BookLibrary` port. Document both deviations in the file headers.
*Touches:* `Core/ConnectLib/`.
*Acceptance:* build succeeds. Tracker updated.

**Task 7a — AOT-clean the reflection-based JSON helpers + TreeDecomposition (interim; user decision 2026-12-12: full AOT-clean before Task 8).**
The Task 17 Verify gate (after Task 7) established that the first Native-AOT publish succeeds but emits 23 non-blocking IL warnings: reflection-based `System.Text.Json` in AuxLib (`JsonSerialization.cs` generic settings helpers — 9; `ExtensionsVarious.cs` `JsonExtensions` — 7) and reflection in `TreeDecomposition` (7). The user decided to make the core fully AOT-clean NOW (before Task 8), pulling this work forward from Task 11. Goals:
- **Settings/Configuration/Profile JSON path → source-gen.** The critical persistence path (settings, `Configuration`, the `Profile` list) must be AOT-safe via `JsonSerializerContext` source generation (following the Task 2 `AudibleJsonContext` precedent) — NOT `[UnconditionalSuppressMessage]` silencing, which would risk breaking persistence at runtime. Resolve the dependency-direction issue (the generic helpers live in AuxLib; the concrete types live in ConnectLib): e.g. give the generic helpers a `JsonSerializerContext`/`JsonTypeInfo` parameter, or add type-specific source-gen'd serialize/deserialize entry points in ConnectLib that the settings/Configuration code routes through. `Profile.cs` (Task 8) will then use the established pattern (no reflection-based `JsonSerializer`).
- **`SerializeToJsonAny` (arbitrary runtime-typed debug dumps).** Source generation fundamentally cannot cover arbitrary runtime types — redesign via `JsonDocument`/reflection-free traversal, or (only if a real fix is infeasible) a narrowly-scoped, documented suppression for this debug-only path. Prefer a real fix; the critical path must NOT be suppressed.
- **TreeDecomposition reflection → keep trim-safe or stub `Dump`.** Standing rule: keep only if it survives trimming, else stub `Dump`. Try `DynamicallyAccessedMembers` annotation propagation first; if reflection over runtime-obtained types (`GetType()`) cannot be made trim-safe without relocating warnings to the public API, stub `Dump` (settings-dump logging only, currently zero callers) and document.
- **Bar:** `dotnet publish src/Core/MacBookLibConnect.Core -c Release -r osx-arm64 -p:PublishAot=true -p:NativeLib=Shared` → **0 IL2xxx/IL3xxx warnings** (the benign runtime-pack linker debug-map noise is excluded); `dotnet build` 0/0; `dotnet test` all pass. Add/adjust tests for any behavior change.
*Touches:* `Core/AuxLib/JsonSerialization.cs`, `Core/AuxLib/ExtensionsVarious.cs`, `Core/TreeDecomposition/`, possibly `Core/ConnectLib/` (source-gen context + dispatch), Core csproj if needed.
*Acceptance:* AOT publish warning-clean (0 IL warnings); build 0/0; tests pass; the settings/Configuration/Profile serialization path is source-gen'd (verify by grep: no reflection-based `JsonSerializer.Serialize<T>`/`Deserialize<T>` on the critical path). Tracker updated.

**Task 8 — Port Connect.lib.core part 2: auth/device-registration/config.**
Port `Login.cs`, `Authorize.cs`, `Profile.cs` (incl. `Authorization`, `TokenBearer`, `DeviceInfo`, `CustomerInfo`, `Configuration`), `ConsoleExternalLoginCallback.cs` (unused but faithful). `Configuration` uses `SymmetricEncryptor` + the config token from `AudibleClient.getConfigurationToken` logic — that logic lives in `AudibleClient.cs` (Task 9) but the token provider interface (`ConfigTokenDelegate`) ports here; wire the hardware token via Task 4's `HardwareId`. Keep the iPhone-emulation registration body, version constants (`IOS_VERSION="26.2"` etc.), PKCE flow, and `/auth/register|/auth/deregister|/auth/token` endpoints byte-identical in behavior. Register body/serial/client-id/code-verifier logic must be unit-testable (keep the `internal` visibility the original used "for testing only"). **AOT note (Task 7a, 2026-12-12):** `Profile.cs`'s profiles-list serialization (`JsonSerializer.Serialize(configuration.Profiles)` / `Deserialize<List<Profile>>`) must use Task 7a's source-gen JSON pattern — do NOT introduce reflection-based `JsonSerializer` calls; the core is AOT-clean as of Task 7a and must stay that way.
*Touches:* `Core/ConnectLib/Login.cs`, `Authorize.cs`, `Profile.cs`, `ConsoleExternalLoginCallback.cs`.
*Acceptance:* build succeeds; `buildDeviceSerial`/`buildClientId`/`createCodeVerifier`/`createSHA256CodeChallenge`/`buildRegisterBody` reachable from the test project (internal + InternalsVisibleTo). **The core must stay AOT-clean:** after porting, `dotnet publish src/Core/MacBookLibConnect.Core -c Release -r osx-arm64 -p:PublishAot=true -p:NativeLib=Shared` must remain warning-clean (0 IL warnings) — `Profile.cs`'s serialization uses Task 7a's source-gen dispatch (the `ConnectJsonContext.cs` header has the exact recipe: a sibling `ConnectFileJsonContext` with `WhenWritingNull` for the `SerializableConfig`/Configuration.json file path; a default-options context whose `JsonTypeInfo` is used explicitly at the encrypt/decrypt blob call sites Profile.cs:280/:293), never reflection-based `JsonSerializer`. Tracker updated.

**Task 9 — Port Connect.lib.core part 3: BookLibrary + DownloadDecryptJob + AaxExporter.** *(Reordered 2026-12-12 — moved ahead of the AudibleApi task: `AudibleClient.cs` constructs concrete `BookLibrary` and both Audible classes hold concrete `BookLibrary` fields, while `BookLibrary.cs` has zero references to them; the old order would not compile.)*
Port `BookLibrary.cs` (largest file — adapt EF calls to Task 6 repository; keep all logic: paged add, resync/remove-marking, duplicate-author cleanup, chapter add/flatten/sort, `setDownloadFilenameAndCodec`, `CheckUpdateFilesAndState` file reconciliation, cover-image dir, `_syncContext.Send` marshaling kept as-is with the null-context direct-execution behavior), `DownloadDecryptJob.cs`, `AaxExporter.cs`. Note: `BookLibrary.cs` uses `R = core.audiamus.connect.Properties.Resources` — port or replace the resx-backed resource references as needed (document the choice).
*Touches:* `Core/ConnectLib/BookLibrary.cs`, `DownloadDecryptJob.cs`, `AaxExporter.cs`, `Core/BooksDatabase/` (repository additions if needed), `Core/Resources/` (if a resx-backed resource class is needed).
*Acceptance:* build succeeds; full Core solution builds with zero references to `Microsoft.EntityFrameworkCore`, `System.Drawing`, `System.Management`, `Microsoft.Win32`, `HtmlAgilityPack` (verify via `dotnet list package` + grep). Tracker updated.

**Task 10 — Port Connect.lib.core part 4: AudibleApi + AudibleClient.** *(Reordered 2026-12-12 — moved after the BookLibrary task; see Task 9 rationale.)*
Port `AudibleApi.cs` and `AudibleClient.cs` verbatim-in-behavior: request signing (SHA256withRSA over the 5-line string, 10-minute time bucket), license fetch + `decryptLicense` (AES-CBC/NoPadding, SHA256-derived key/IV, voucher parse), paged library fetch, download with iPhone user-agent, decrypt via **AAXClean 3.1.0** (add package; `AaxFile`, `SetDecryptionKey`, `ConvertToMp4aAsync`, progress events, `_Mono`/`_Stereo` rename), cover images, product info, persistent-state pass-throughs. Adapt: `Logging.Level >= 3` temp-JSON dumps keep working (they're portable); `AsUncIfLong` no-ops; the concrete `BookLibrary` dependency resolves against Task 9's ported `BookLibrary` (which itself uses Task 6's repository). Verify AAXClean for AOT-hostile patterns (grep its assembly for `Emit`/`Activator.CreateInstance` on open source if needed; record findings in the commit).
*Touches:* `Core/ConnectLib/AudibleApi.cs`, `AudibleClient.cs`; Core csproj (AAXClean).
*Acceptance:* build succeeds; no EF types referenced anywhere in Core (grep check). Tracker updated.

**Task 11 — Native-AOT publish + C-ABI interop facade.**
Create `Core/Interop/MblcApi.cs` (+ supporting marshaling types) implementing the Section 2.3 contract with `[UnmanagedCallersOnly]` exports; hand-write `macos/Interop/include/mblc.h` and `macos/Interop/module.modulemap`; add a publish script `src/Core/publish-macos.sh` (`dotnet publish -c Release -r osx-arm64 -p:PublishAot=true -p:NativeLib=Shared`). Fix whatever AOT/trimming warnings block the publish. **(Note 2026-12-12: the reflection-based `System.Text.Json` → source-gen contexts and the TreeDecomposition keep-or-stub work were pulled forward to Task 7a per the user's full-AOT-clean-now decision; Task 11 retains the publish script, C-ABI facade, `mblc.h`, module map, and any AOT fixes that remain — e.g. `RegexOptions.Compiled` → drop flag, and AAXClean patterns surfaced by Task 10.)**
*Touches:* `Core/Interop/`, `macos/Interop/`, `src/Core/publish-macos.sh`, possibly earlier folders for AOT fixes.
*Acceptance:* `./src/Core/publish-macos.sh` produces the core dylib — **NOTE (2026-12-12, Verify gate): the actual artifact is named `libMacBookLibConnect.Core.dylib`** (the assembly name keeps its dot), not `libMacBookLibConnectCore.dylib` as Section 2.3 assumed; the publish script and the Task 13 Xcode copy phase / module-map linking must use the real name. `nm -gU` shows the `mblc_*` exports; `clang -fsyntax-only macos/Interop/include/mblc.h` passes. Tracker updated.

**Task 12 — xUnit fidelity test suite (NEW tests; nothing existed to port).**
Create tests in `src/Core/MacBookLibConnect.Core.Tests/` covering: `SymmetricEncryptor` encrypt/decrypt round-trip + tamper detection (bad signature throws); PKCE — `createCodeVerifier` length/charset, `createSHA256CodeChallenge` matches an independent SHA-256 computation, `buildClientId` hex equals expected for a known serial; `buildRegisterBody`/license-request-body JSON validity + required fields; `AudibleApi.decryptLicense` against a synthetic fixture (encrypt a known voucher JSON with the derived key/IV in the test, assert decryption); `Configuration` encrypt/decrypt round-trip via `SymmetricEncryptor`; settings JSON save/load round-trip; `CompactJson`/`ValidateJson`/`ExtractJsonStructure`; `AudibleLogin.BuildAuthUri` param set for us/de/uk + pre-Amazon restriction; chapter-tree add/flatten/sort via the repository; `setDownloadFilenameAndCodec` naming; `FileEx.Copy` correctness; `ExImage.FindImageFormat` magic-byte sniffing on tiny generated fixtures; `ERegion`/locale table spot checks.
*Touches:* test project only (+ `internal` visibility tweaks in Core if a member is unreachable).
*Acceptance:* `dotnet test src/Core/MacBookLibConnect.Core.Tests` passes 100%. Tracker updated.

**Task 13 — SwiftUI app scaffold + interop integration.**
Create the Xcode project under `macos/` (SwiftUI, macOS deployment target — pick per current Xcode 27.2 defaults/support range; record choice), module map + header wired as a Swift module `MBLC`, build-phase script invoking `src/Core/publish-macos.sh` and copying the dylib into the bundle, and a minimal `CoreBridge` Swift wrapper (event-callback → MainActor marshaling; `async/throws` wrappers; string ownership handled via a `MblcString` RAII type). App entry with a placeholder window and a "Core version / init" smoke button calling `mblc_init`.
*Touches:* `macos/` (new), `src/Core/publish-macos.sh` (if tweaks needed).
*Acceptance:* `xcodebuild -project macos/MacBookLibConnect.xcodeproj -scheme MacBookLibConnect build` succeeds; app launches and the smoke button reports OK (verifiable via screenshot or log). Tracker updated.

**Task 14 — SwiftUI feature screens.**
Implement: (a) profiles/login — region picker, "Sign in" opens the browser via `NSWorkspace` with `mblc_login_begin` URL, paste-URL field → `mblc_login_complete`, profile list with select/remove (mirrors `NewProfileForm`/`ManageProfilesForm` behavior); (b) library view — table of books with state icons matching `EConversionState` semantics, resync button, cover images from the img dir; (c) settings — download dir / export dir via `NSOpenPanel`, quality picker (reduced choices), toggles (auto-refresh, auto-update-library, multi-part, keep-encrypted, adult, hide-unavailable, export-to-aax), initial sorting — persisted via `mblc_settings_*`; (d) convert view — selection → `mblc_convert_start`, per-item progress + cancel, driven by the event callback. No live-service verification; UI smoke only.
*Touches:* `macos/MacBookLibConnect/` sources.
*Acceptance:* app builds; each screen renders with mocked/empty core state; manual smoke notes recorded in commit message. Tracker updated.

**Task 15 — Cleanup, docs, final verification.**
Remove any leftover Windows-only artifacts from the port (none expected if earlier tasks were clean); write `README.md` for the new repo (build instructions: dotnet publish script, xcodebuild; data-dir location; known deviations list); record the final list of intentional behavioral deviations from the original (collect the `// Ported from` header comments + Section 5 answers); final full verification: clean `dotnet build`, `dotnet test`, `publish-macos.sh`, `xcodebuild`.
*Touches:* repo-wide, `README.md`.
*Acceptance:* all four verification commands pass from clean; README committed; tracker fully ticked.

**Task 16 — Progress-tracker hygiene (standing; executed as the last step of EVERY task).**
This is not optional bookkeeping: every task's final actions are (1) tick its Section 4 checkbox, (2) rewrite the "Current state / next step" note (include date, what was done, what's next, any new open questions discovered), (3) commit. If a task discovers a blocking ambiguity, it updates Section 5 instead of guessing and leaves the note pointing at the decision needed.

**Task 17 — Per-task Verify gate (standing; launched by the SUPERVISOR after EVERY task agent hands back, before launching the next task).**
After each task agent commits its work, the supervisor launches a small, temporary **Verify** subagent (one at a time, like all task agents) that runs the full verification gauntlet and **fixes any issues it finds** before handing back, so the next task always starts from a green, AOT-clean baseline:
1. `dotnet build src/MacBookLibConnect.sln` → 0 errors (0 warnings is the bar; fix new warnings).
2. `dotnet test src/Core/MacBookLibConnect.Core.Tests` → all tests pass.
3. **Native AOT publish:** `dotnet publish src/Core/MacBookLibConnect.Core -c Release -r osx-arm64 -p:PublishAot=true` (toolchain confirmed present 2026-12-12: Apple clang 21.0.0 via Xcode 27.2 + `microsoft.dotnet.ilcompiler` / `runtime.osx-arm64.microsoft.dotnet.ilcompiler` cached). Must compile clean; fix AOT/trimming/IL2xxx/IL3xxx diagnostics it can fix locally (source-gen JSON contexts, drop `RegexOptions.Compiled`, trim-safe reflection, etc.).
The Verify agent fixes code-level issues and commits them as its own checkpoint. It does **not** edit plan.md Section 4 or the state note (those belong to the task agent's finisher) — it reports results to the supervisor. It **escalates** to the supervisor any change that is architectural or reserved for a later task (e.g., decisions the plan assigns to Task 11) rather than forcing them. **Note:** enforcing AOT cleanliness per-task shifts that work left from Task 11; Task 11 still owns the publish script (`publish-macos.sh`), the C-ABI facade (`MblcApi.cs`), `mblc.h`, and the module map. If a task's code legitimately cannot AOT-publish yet because a planned later-task decision is pending, the Verify agent documents it in its report instead of blocking.

---

## Section 4 — Progress tracker

- [x] Task 1: Scaffold the C# core solution
- [x] Task 2: Port CommonTypes.lib.core + Audible.json.core
- [x] Task 3: Port AuxLib.core (cross-platform subset)
- [x] Task 4: macOS platform services (SystemMgmt replacement)
- [x] Task 5: Port TreeDecomposition.core + CommonUtil.lib.core
- [x] Task 6: Port BooksDatabase.core (Q1 resolved: hand-rolled SQLite access)
- [x] Task 7: Port Connect.lib part 1 (glue/settings/HTTP)
- [x] Task 7a: AOT-clean reflection-JSON + TreeDecomposition (interim; full AOT-clean now — user decision 2026-12-12)
- [x] Task 8: Port Connect.lib part 2 (auth/device-registration/config)
- [x] Task 9: Port Connect.lib part 3 (BookLibrary + DownloadDecryptJob + AaxExporter)
- [x] Task 10: Port Connect.lib part 4 (AudibleApi + AudibleClient)
- [x] Task 11: Native-AOT publish + C-ABI interop facade
- [x] Task 12: xUnit fidelity test suite
- [x] Task 13: SwiftUI app scaffold + interop integration
- [ ] Task 14: SwiftUI feature screens
- [ ] Task 15: Cleanup, docs, final verification
- [ ] Task 16: Progress-tracker hygiene (standing rule — see Section 3; tick this only when all others are done)
- [ ] Task 17: Per-task Verify gate (standing rule — see Section 3; supervisor runs this after every task; no single checkbox)

---

## Section 5 — Risks and open questions

**Q1 — EF Core vs. Native AOT — RESOLVED 2026-12-12: user approved the default (hand-rolled SQLite data access; strict Native AOT kept).** The original persists everything through EF Core 9 (`BooksDatabase.core`), including lazy-loading proxies via Castle.Core (`Microsoft.EntityFrameworkCore.Proxies`, `BookDbContextLazyLoad`, `InternalsVisibleTo("DynamicProxyGenAssembly2")`). EF Core is not compatible with Native AOT (runtime expression compilation / reflection-heavy model building), and Castle proxies are definitively incompatible. The decided architecture (Native AOT core) therefore cannot keep EF Core. **Default plan:** replace EF Core with a hand-rolled data-access layer over `Microsoft.Data.Sqlite` that reproduces the exact SQLite schema from the 5 EF migrations, adapting `BookLibrary.cs` call sites (eager loading replaces lazy loading). **Resolution (2026-12-12):** the user approved the default — hand-rolled data access over `Microsoft.Data.Sqlite` reproducing the exact 5-migration schema, with `BookLibrary.cs` call sites adapted to eager loading. The alternative (abandoning strict Native AOT) was rejected. Task 6 is unblocked.

**Q2 — macOS hardware ID for config encryption.** `AudibleClient.getConfigurationToken` derives the AES token for `Configuration.json` from `ROT13(username)` + WMI CPU ID + motherboard ID (`src/SystemMgmt.core/`, `src/Connect.lib.core/AudibleClient.cs:230-254`). WMI doesn't exist on macOS. Default plan: IOPlatformUUID (both components), which also means configs encrypted on a Windows machine can never be decrypted here (they're machine-bound anyway). Confirm or specify a different identifier.

**Q3 — Data directory on macOS.** `ApplEnv.LocalApplDirectory` uses `Environment.SpecialFolder.LocalApplicationData`, which .NET maps to `~/.config` on macOS (XDG-style), giving `~/.config/audiamus/MacBookLibConnect/{config,data,img,log,settings,tmp}`. Apple convention would be `~/Library/Application Support/...`. Default plan: keep the .NET mapping (zero code change, fully portable). Human may prefer the Apple location — one-line change in `ApplEnv` either way.

**Q4 — AAXClean under Native AOT.** AAXClean 3.1.0 has no runtime package dependencies (verified via nuspec) and is pure managed C#, but its internals (AES/MP4 muxing) have not been audited for reflection/Emit. Task 9/11 include a verification step; if it fails, fallback options: vendor+patch the source, or shell out to a bundled tool (last resort — breaks the in-process design).

**Q5 — Self-update - RESOLVED: user decided we do not want self update.** `CommonUtil.lib.core/OnlineUpdate.cs` downloads and runs a Windows InnoSetup `.exe` (via `res/Setup.json` on GitHub raw + MD5). There is no macOS equivalent in scope. Default plan: drop the feature entirely from the port. If updates are wanted later, Sparkle or Homebrew cask would be the macOS-native routes — separate future project.

**Q6 — Localized resources - RESOLVED: user decided we do not want localization. Hardcoded english is fine.** The core reads `.aaxc`/`.m4b`/`.aax` extensions and log/UI strings from `Properties/Resources.resx` (WinForms-generated). Default plan: hardcode the three extensions as constants in Core (values verified from the resx) and leave all UI string localization to SwiftUI. Confirm this is acceptable (it changes where strings live but not behavior).

**Q7 — Threading model - RESOLVED: user approved using a lock inside the repository layer for Sqlite Write safety** `BookLibrary` captures `SynchronizationContext.Current` at construction (the WinForms UI thread in the original) and marshals `SaveChanges` via `Send` (`BookLibrary.cs:32-37,208-235`). Outside a UI context the context is null and the extension helpers execute delegates directly (`ExtensionsSyncContext.cs`) — i.e., DB writes happen on whatever thread calls them, with EF's (absent) thread affinity. The port keeps this structure but with the hand-rolled repository it becomes a real concurrency question (SQLite writes from multiple threads). Default plan: serialize DB writes through a dedicated queue/lock inside the repository layer; document as a deliberate, behavior-preserving adaptation. Flag if a human prefers a different model.

**Q8 — `ConsoleExternalLoginCallback`.** Public console-based login helper in `Connect.lib.core` with no caller in this repo (the GUI uses `NewProfileForm` + `ShellExecute`). Default plan: port it anyway (it's small and faithful) but mark unused; SwiftUI login will use its own paste-URL flow. Drop instead if preferred.

**Q9 — `RegexOptions.Compiled` and other AOT nits.** `BookLibrary.cs` (`_regexSeries`) and `OnlineUpdate.cs` use `RegexOptions.Compiled`; under Native AOT this is not supported (ignored at best). Default: drop the flag. Trivial, listed for completeness.

**Q10 — fidelity verification without credentials.** With no Audible account, request-signing, registration, and license-decryption paths can only be verified by unit tests against synthetic fixtures and by line-level diff review. This is an accepted limitation per the task brief, but it means the first real-world run (by the user, with credentials) is itself a test event — expect possible small fixes there (e.g., Audible API drift since 2026; the original already bumped version constants once for throttling, see comments in `Authorize.cs:25-35` and `Login.cs:91-99`).

**Additional risks noted during survey (no decision needed, awareness only):**
- `ApplEnv` relies on `Assembly.GetEntryAssembly()` + assembly attributes, which return null under Native AOT — handled in Task 3 by hardcoding constants.
- `System.Web.HttpUtility` (`Profile.cs`, `ExtensionsVarious.cs`) is fine cross-platform; no action.
- The original solution file is still named "AaxAudioConverter 2.x.sln" (legacy); the new solution is named `MacBookLibConnect.sln`.
- `res/Setup.json` and the InnoSetup script are Windows-install artifacts; not ported (see Q5).
- First restore needs network access to nuget.org (AAXClean, Microsoft.Data.Sqlite, xUnit are not in the local cache).