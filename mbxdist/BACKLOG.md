# MBXDist Backlog

Work that is not scheduled. MBXDist does none of this today.

## Use every file in a build

A build folder holds more than the components MBXDist installs. The window lists the rest under **Other files**. They include `mbxutil.exe`, the `pde\*.json` files for MBXGo, schemas, READMEs, licenses and SBOMs.

To make them useful:

- Decide which files are worth installing and where each one belongs. `mbxutil.exe` is the first candidate. The `pde` files may not be needed.
- Describe each installable file in the manifest with a destination and a row, like the current components.
- Decide how to trust files that carry no signature, such as JSON and documentation.

## Show what is new

Each group, such as **MBXHub** or **TrueDat**, tells its news at three levels. The [download page](https://mbxhub.com/download.html) uses the same three.

| Level | What it holds | Where it shows |
| --- | --- | --- |
| **Headline** | Release name, build, date and one line about it | On the group row, always visible |
| **Summary** | The few changes that matter most, under short headings | Opens under the headline |
| **Detail** | The full changelog | Opens from a link in the summary |

### Fields

The three levels are data, stored for each version of a group. The download page and MBXDist fill their own layouts from the same fields.

| Field | Level | Example |
| --- | --- | --- |
| `name` | Headline | Liner Notes |
| `version` | Headline | 0.5.5.5 |
| `build` | Headline | EV4.2 |
| `date` | Headline | 2026-12-22 |
| `tagline` | Headline | Newest features, less tested. |
| `summary` | Summary | A list of headings, each with its items |
| `detail` | Detail | Where the full changelog is |

Every field is optional. Show the ones that are defined and leave out the rest, with no placeholder text. `build` is shown as written and never interpreted. Start with the next release. Earlier versions keep the notes they have.

### Rules

- Each level is shorter than the next and says nothing the next one does not. The summary picks from the changelog, and the headline names the release.
- Write the headline and summary once for each version. The download page and MBXDist show the same copy, so they cannot differ.
- They belong to the version and stay with it as it moves from Preview to Current to Previous.
- Keep the summary short. When a new build adds changes, revise the summary for the whole version instead of adding a list for each build. The changelog keeps the history of each build.
- They are plain text without markup, so each place can use its own style.
- MBXGo and Cast are part of the MBXHub group and have no headline of their own.
- A group with none of these fields keeps its normal row. MBXDist does not make one up from a changelog.

### Where each group's detail comes from

| Group | Detail | Needed first |
| --- | --- | --- |
| MBXHub | `/changelog` on the running Hub, in the browser. MBXGo adds `CHANGELOG-mbxgo.md` from the build folder. | Nothing. Both exist. |
| TrueDat | `CHANGELOG.md` from its build folder, in the file window | Publishing copies the file beside `truedat.exe`. |
| DiffyCat | None | A changelog, if it gets one. |
| MBXDist | Its own changelog, from a link in the header | A changelog to write and build in. |

MBXHub has a headline and summary on the download page today. TrueDat and DiffyCat need theirs written.

### The Hub's changelog link

The page describes the version that is running, so the link appears after the update.

1. The update finishes and MusicBee starts again.
2. MBXDist finds the updated Hub's port in `%LOCALAPPDATA%\MBXHub\instances.json`, using the entry for the selected Plugins folder. One PC can run several Hubs.
3. It asks that address for `/system/version` until the Hub answers with the version just installed. It stops after two minutes.

There is no link while MusicBee is closed, while the Hub still runs the old version or when the destination is on another PC. A missing link is never an error and never affects the update.

### The file window

Changelogs, READMEs and the rest can already be read under **Other files**, as plain text. Show the headings, lists, tables and links in Markdown files as formatted text, with a switch back to plain. Do this without a new dependency or a browser control.

### To decide

- The manifest carries the fields. A build folder without a manifest needs another way, such as a small JSON file with the same fields beside each group's program.

## Give each row a type and a source

Treat the manifest as a table with one row per file. The group is already a field that only orders and nests the rows. Two more fields would extend it:

- **Type** says what the file is, such as a plugin, program, tool, data file or document. It could decide how the file is checked and whether it is installed or only listed.
- **Source** says where that file comes from, such as the build folder, another folder, a sharing Hub or a web address. Rows in one list could then come from different places.

A row without these fields keeps working as it does today.

## Check for builds online

Let a manifest point to files in another location, including a web address, so MBXDist can check for updates without a build folder or share.

- The window already takes its names and grouping from the loaded manifest. A manifest from another location can use the same rows.
- The publishing process owns the manifest. Each publish adds or updates the rows for the files it built, with their version, date, size and hash, then signs the manifest. Nobody edits it by hand.
- MBXDist is downstream. It checks the manifest's signature, compares the published rows with the installed files and never writes to the manifest.
- Keep the manifest separate from the client, so a new build does not need a new MBXDist.
- The manifest can hold several versions of a file. What it holds decides what MBXDist can offer:
  - **Current** is the recommended build, from `mbxhub.com/downloads/rc/`.
  - **Preview** is always the latest build, for people who choose it, from `mbxhub.com/downloads/preview/`.
  - **Previous** lists the last four versions before Current from [`publish`](../publish), newest first, with one build for each. It uses the latest build in the folder, which is the one with the highest build number in its name. Labels such as DV, EV and RC are shown as they are and never used to sort or compare.
- Adding a build to `publish` also writes its manifest rows, in the same step. The rows list the files in that bundle, so a build with fewer files simply has fewer rows.
- Builds already in `publish` have no manifest rows. Add them for the four listed versions by reading their bundles. Older builds stay in `publish` for manual download.
- Publishing a new build updates the Preview rows. Promoting a build to Current updates the Current rows. Each happens in the same step as the file copy.
- The channel downloads keep the same file name while their contents change. Prefer rows that point to the bundle with the build number in its name, so a row's hash always matches its file.
- Choosing a Previous build is a deliberate step back. A normal update keeps a newer installed file, so this choice has to allow older files for that one install.
- Current replaces today's Stable channel name.
- The published builds are zip bundles, so a row needs the bundle's address and the name of the file inside it. MBXDist downloads the bundle once, checks it and takes out the files it needs.
- Decide where the manifest is hosted.
- Keep folder and peer updates working offline. Checking online stays optional.
