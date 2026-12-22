# MBXDist

Local distribution and update client for the MBXHub family (`halrad.mbxhub.*`).

Status: WIP. This is unreleased code; there is no deployed-client compatibility or migration contract. The embedded core channels currently reference Stable 0.5.5.3 and Preview 0.5.5.4 from the local release artifacts. Their payload paths must be staged and validated before distribution. A real release requires final package artifacts, valid embedded hashes, signing, and explicit publication.

MBXDist is a framework-dependent Windows x64 program. Install the **.NET 10 Desktop Runtime (x64)** on receiving PCs. The Windows app host handles a missing runtime at launch. Public publishing bundles the release metadata inside the single EXE for signing. Internal publishing can omit it entirely. Distribute the published output.

## Use

Run without arguments to open the installer. Choose a source and an existing MusicBee Plugins folder. The installer remembers the last applied source and destination for each config. Opening the window, scanning and browsing do not install files or check the public feed.

### Pull from a Hub

1. Deploy a matched, signed plugin and Shell to the first machine with the existing deploy scripts. In MusicBee, open **MBXHub settings → API Access → Access Profile → Remote Control → Share installed builds with MBXDist**. Sharing defaults off and requires LAN discovery and remote REST access.
2. On a receiving machine, choose **Peer (Local network)**. The receiver can scan before MusicBee is running. **Scan again** refreshes the list. **Sharing only** filters it to sources advertising build distribution.
3. Inspect the running version, Peer Distribution status and TrueDat column. Select a row to see the full build and TrueDat details. **Advertised** becomes **Available** after the inventory checks out. An installed build on disk may differ from the one running. Use the offered files column to review what will be installed.
4. Choose the destination, review MBXHub and Shell together, and optionally select MBXCast or MBXGo. Confirm **Replicate**. Each file is checked for size, hash, Windows signature, pinned signer, product, original filename and version. Unavailable optional components stay untouched. Existing installations, older versions and unordered changes require review.

Discovery uses a three-second SSDP search and probes up to 32 responding local IPv4 endpoints. The TrueDat count includes published tracks with scan features. The details distinguish catalog and store data. Current and Behind compare the published generation with the last observation of that Hub's own store. A scan time is shown only for a matching successful scan. A list scan is partial. Older or restricted Hubs can lack that information. Replication never transfers the library or analysis store.

### Pull from a folder

Choose **Internal (Folder)** and **Browse for folder**. Select the directory containing the loose files, locally or by UNC path. No mapped drive, public feed, release catalog or running Hub is required. The same verification and installation rules apply. Only the four recognized binaries can be copied, each at most 256 MiB.

If a file is locked, close its owner and choose **Finish pending files**. Verified staging under `<config>.work` can finish offline. **Verify installed files** checks the recorded selection. CLI `repair` can restore missing files from the cache or the original source if it still offers the exact bytes. Resolve unrecognized or conflicting local files before retrying. A reviewed new selection can supersede a pending local operation.

### Published channels and automation

Use `gui --config <test-state-file> --feed <http-or-https-url> --no-self-update` to open a window with isolated test state and a test feed. CLI commands remain available for automation. No new third-party UI dependency is used.

Stable and Preview versions come from the embedded public catalog. A local-source config supports `status`, `verify` and `repair` without that catalog. Use the window for local pulls. Unqualified `check` and `update` refuse to switch a saved local source. To return to public distribution, select a published channel and confirm the change, or run `update halrad.mbxhub.core --channel stable --switch-channel` after pending work is finished.

| Command | Behavior |
|---|---|
| `list` | Show the embedded recommendations. |
| `init <root> <absolute-path>` | Map an install root; `init` alone shows mappings. |
| `check` | Inspect installed packages against the recommendations and report pending or damaged installations. Catalog members not installed are informational. |
| `update [id...]` | Install explicitly selected packages and their dependencies. Without IDs, update only installed packages or interrupted installations. |
| `verify [id...]` | Check installed files using trusted embedded hashes, sizes and signature policy. Without IDs, inspect recorded packages. |
| `repair [id...]` | Restore damaged files when this client carries trusted metadata for the installed version. Otherwise report the unavailable metadata. |
| `status` | Show recorded packages, interrupted operations and target mappings. |
| `version` / `help` | Show client version or usage. |
| `validate-feed --feed-root <absolute-path>` | Validate embedded metadata and the local feed's actual bytes before release staging. |

Options: `--channel stable|preview`, `--switch-channel` (update with an explicit channel only), `--destination <absolute-folder>` (update only), `--config <state-file>`, `--feed <http-or-https-url>`, `--json`, `--yes`, `--no-self-update`. Options may precede the verb. Unknown verbs, flags and package IDs are errors.

`--dry-run` works with `check`, `update`, and `repair`. It does not self-update, download, apply files, create state, take a file lock, or write diagnostics. It can read installed files to plan the work. `--json` produces machine-readable output; self-update progress goes to stderr and the caller receives the replacement process's exit code.

For an initial installation, choose a package deliberately:

```powershell
.\mbxdist.exe list
.\mbxdist.exe init musicbee-plugins 'C:\Path\To\MusicBee\Plugins'
.\mbxdist.exe update halrad.mbxhub.core --dry-run
.\mbxdist.exe update halrad.mbxhub.core
.\mbxdist.exe verify
```

Use `validate-feed` to verify both channels against the staged payloads. Hashes and sizes were derived from local release ZIP contents; no remote payload publication is implied.

## Trust and recovery

Package files are checked for size and SHA-256 before installation. Resources marked `authenticode: true` also require valid Authenticode plus a pinned **SHA-256 certificate hash**. Unsigned third-party files use `authenticode: false`; their authenticity comes from the hash embedded in the signed client. The pin itself is never supplied by a runtime flag or editable state file.

An apply operation prepares and verifies all resources of a package before changing its targets. Dependencies precede their dependents; a failed or pending dependency blocks the dependent. Targets may not overlap. Replacement files are staged beside their destination so the final replacement stays on one volume.

In public channel installs, locked targets produce `<target>.pending`. Close the application holding the file and repeat `update`. Pending bytes are verified again and can finish offline. A partial installation records intent before any target changes; retries reconcile already-correct targets and pending files against embedded metadata. A package is recorded as installed only after all resources apply. This is recoverable application, not an all-or-nothing transaction across packages.

State defaults to `%LOCALAPPDATA%\MBXDist\mbxdist-state.json`. Each config has its own `.lock`, `.bak`, and `.work` paths. Concurrent operations using the same config are refused. Saves use atomic replacement; an unreadable primary can be recovered from its backup. Bounded structured diagnostics stay under `<config>.work\operations.jsonl`. Remote telemetry is not enabled.

A published client checks for a newer signed client before public `check` or `update` operations and when applying a public channel in the window. An unreachable feed leaves it using its current embedded recommendation. Use `--no-self-update` when deliberately working offline. Ordinary development builds do not replace themselves.

Installed versions newer than the recommendation are `ahead` and are **never automatically downgraded**. To deliberately switch from newer Preview to older Stable, select Stable and click the version-specific action in the window, or run `update halrad.mbxhub.core --channel stable --switch-channel`. Ordinary `--yes` is not downgrade permission. Interrupted switches retain their original channel, version, and explicit switch intent for retry. Finish pending work before selecting another channel.

Verification and repair use trusted metadata for the installed version independently of the selected recommendation. Missing metadata is a verification failure. A config cannot silently move an existing installation to another folder: use a separate config for a second installation.

Operations also lock destination paths across configurations for the same Windows user and recheck file health after acquiring those locks. The lock directory is `%LOCALAPPDATA%\MBXDist\target-locks`. Cross-user concurrency is not covered by this coordination.

## Exit codes

`0`: success/no actionable installed-package changes. `10`: installed packages need updating, repair, or pending completion. `20`: resource staged pending. `30`: verification failure or trusted metadata unavailable. `1`: argument, dependency, I/O, or other failure. If a pending dependency blocks a requested parent, the invocation reports the blocked dependency as an error rather than claiming that the parent was installed.

## Development and verification

Install the .NET 10 SDK and Visual Studio's **.NET desktop development** workload. The solution's `.vsconfig` declares the workload. The Core project uses the sibling `fireants/src/SsdpCore/SsdpCore.csproj` when present. Override `SsdpCoreProject` for a different source location. Without that checkout, supply the first-party `Halrad.SsdpCore` 0.5.0.2 package in a configured offline feed. Receiver machines only need the published client and Desktop Runtime.

From this directory, with build authorization, run the Release checks.

```powershell
dotnet build MBXDist.sln -c Release
dotnet test MBXDist.sln -c Release
```

Core tests cover the engine; Windows tests cover command parsing, executable invocation, handoff, and the update/verify/repair lifecycle. Synthetic feed tests isolate signing from installation behavior. The real positive signature test requires `MBXDIST_SIGNED_FIXTURE` and `MBXDIST_SIGNED_THUMBPRINT` (SHA-256); without them it is skipped. Passing synthetic tests is not proof of a signed public release.

See [PLAYBOOK.md](PLAYBOOK.md) for artifact publishing, promotion, signing and release checks. No package is added merely by making it visible in the catalog: the user selects what to install.
