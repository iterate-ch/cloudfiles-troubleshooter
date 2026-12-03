# AGENTS.md

This file provides guidance to AI coding agents (Claude Code, Codex, …) when working with code in this repository.

## Project overview

`cloudfiles-troubleshooter` is a small Windows-only .NET console tool (GPLv3, iterate GmbH) that removes stale
[Cloud Files API](https://learn.microsoft.com/windows/win32/cfapis/cloud-files-api-portal) sync roots and placeholders
left behind by a crashed or killed sync provider — primarily Mountain Duck's `cloudfiles` connect mode and its
`windows/cloudfiles-test` integration tests (hang-dumped test runs leave sync roots registered under
`…\cloudfiles-test\target\Deploy_<user> <timestamp>\SyncRoots`).

## Build and run

- Requires a .NET 10 SDK (`global.json`, `rollForward: latestFeature`: newest installed 10.0.x, never 11). CsWin32's
  generated overloads differ between SDK versions — call the raw pointer signatures of generated P/Invokes rather than
  convenience overloads (e.g. `out T`) that may not be generated on CI. Target framework is
  `net10.0-windows10.0.26100.0`, minimum OS 10.0.17763, so it only runs on Windows; building on macOS/Linux needs
  `-p:EnableWindowsTargeting=true` and is not part of any workflow.
- Build: `dotnet build`
- Release artifact (single-file, self-contained, trimmed exe, as shipped):
  `dotnet publish src/CloudFiles.Troubleshooter.csproj -c Release -r win-x64 -o out/win-x64 -p:Version=<x.y.z>`
  (also `win-arm64`). `UseArtifactsOutput` is on, so without `-o` output goes to `artifacts/`.
- Run: `cloudfiles-troubleshooter clean [patterns…] [--root <dir>] [--what-if] [--confirm]` and
  `cloudfiles-troubleshooter prune <path> [--confirm]`.
- There are no tests and no lint step; code style comes from `.editorconfig` (tabs in `*.cs`, usings outside the namespace,
  system usings first, separated import groups).

## Architecture

- `Program.cs` wires two [Spectre.Console.Cli](https://spectreconsole.net/cli/) commands. Commands implement
  `IAppCommand<TSettings>` (`src/Commands`), which adapts Spectre's `ICommand` so each command gets a typed `Validate`
  and `ExecuteAsync`. Shared switches `--confirm` / `--what-if` live in `AppCommandSettings`.
  - The build is trimmed: every command needs a `[DynamicDependency]` on `Main`, and Spectre assemblies are kept via
    `TrimmerRootAssembly` in the csproj. New commands must be added to both `config.AddCommand` and the attributes.
- **`clean`** works purely on the registry. `Validate` enumerates `HKLM\…\Explorer\SyncRootManager\<id>\UserSyncRoots`
  and marks entries for removal only if they belong to the **current user's SID**, their `DisplayNameResource` matches
  one of the glob patterns (`Microsoft.Extensions.FileSystemGlobbing`, case-insensitive, `*` does not cross `/`; use
  `**/*` for "all"), and their path is below `--root`. No match → validation error (non-zero exit), which callers
  must treat as "nothing to do". `ExecuteAsync` then calls `StorageProviderSyncRootManager.Unregister`, removes the
  user value and, if no other user remains, the whole SyncRootManager key (needs admin), and finally the per-user
  Explorer namespace (`HKCU\…\Desktop\NameSpace\{clsid}` + `HKCU\Software\Classes\CLSID\{clsid}`) once all sync roots
  of a namespace are gone. Namespace entries whose sync root registration is already missing are not discovered.
- **`prune`** works on the filesystem: recursively visits every entry, connects/disconnects to clear the sync-root
  dirty flag, resets ACLs to inherited defaults, strips read-only, temporarily registers a parent sync root if a
  placeholder is outside one, marks placeholders in-sync with on-demand population disabled
  (`CfUpdatePlaceholder`), unregisters any sync root and deletes. It deletes the given path itself; `--what-if` is
  rejected. Note `--confirm` currently aborts when the user *confirms* (inverted check in `PruneCommand`).
  `prune` first switches the process to `PHCM_EXPOSE_PLACEHOLDERS`: in the default disguise mode, a placeholder of a
  sync root without a connected provider reports neither the reparse point nor the cloud reparse tag
  (`GetFileInformationByName` succeeds with tag 0). No placeholder is then detected, the repair is skipped and partial
  directories cannot be listed.
  A placeholder in a folder that is neither sync root nor placeholder is left over from a sync root whose provider was
  killed and which was unregistered afterwards (e.g. by `clean`). Deleting it fails with "cloud file provider is not
  running" / "exited unexpectedly". `prune` registers the folder again, connects and disconnects, and unregisters it,
  which reverts its placeholders and deletes the dehydrated ones (observed on the Mountain Duck CI runner). A
  placeholder with a read-only ACL (as Mountain Duck writes for read-only remote files) is not reverted, and its ACL
  cannot be reset without a connected provider, so `prune` resets the ACLs of the whole folder while connected.
  Some nested placeholder folders still survive the revert; they are handled the same way one level down.
- Native interop is generated by [CsWin32](https://github.com/microsoft/CsWin32) from `src/NativeMethods.txt` (add
  APIs there instead of hand-written P/Invoke); WinRT `Windows.Storage.Provider` APIs come from the Windows TFM.
  `GlobalUsings.cs` imports `PInvoke`, `AnsiConsole` and `Consts` statically. ntdll APIs such as
  `RtlSetProcessPlaceholderCompatibilityMode` are generated into `Windows.Wdk.PInvoke` instead.
- `src/System/IO/PathInternal.cs` uses `UnsafeAccessor` to call BCL internals (`EnsureExtendedPrefixIfNeeded`,
  `FileSystemSecurity.Persist`) so long paths (`\\?\`) work for Cf* calls and ACL resets — keep paths passed to native
  APIs wrapped with it.
- `OptionParser.cs` is an unused leftover from before Spectre.Console.Cli.

## Release and GitHub Action

- Package versions are managed centrally in `Directory.Packages.props`. The `<Version>` in `Directory.Build.props`
  is stale; the release version is taken from the tag.
- `.github/workflows/release.yml`: pushing a tag `v*` builds `win-x64` and `win-arm64` on `windows-latest`, zips
  `cloudfiles-troubleshooter.exe`, `COPYING` and `THIRD-PARTY-NOTICES.txt` into
  `cloudfiles-troubleshooter.win-<arch>.zip` and publishes a pre-release (or attaches to an existing release).
  `workflow_dispatch` only builds the zips as a workflow artifact.
- `action.yml` is a composite action (Windows runners only, no-op elsewhere) used by Mountain Duck CI before checkout
  and after tests. It downloads the release zip matching the tag it is referenced by (or input `version`) into the
  runner tool cache, prunes every directory named `SyncRoots` below `path` without descending into reparse points,
  then runs `clean '**/*' --root <path>`. The asset names and zip layout are a contract between `release.yml` and
  `action.yml` — change both together.
