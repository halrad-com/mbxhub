# MBXDist Backlog

Work that is not scheduled. MBXDist does none of this today.

## Use every file in a build

A build folder holds more than the components MBXDist installs. The window lists the rest under **Other files**. They include `mbxutil.exe`, the `pde\*.json` files for MBXGo, schemas, READMEs, licenses and SBOMs.

To make them useful:

- Decide which files are worth installing and where each one belongs. `mbxutil.exe` is the first candidate. The `pde` files may not be needed.
- Describe each installable file in the manifest with a destination and a row, like the current components.
- Decide how to trust files that carry no signature, such as JSON and documentation.

## Show what is new

Use the release notes that already lead the [download page](https://mbxhub.com/download.html). Three levels, from short to complete:

1. **A headline for each group.** MBXHub, TrueDat and DiffyCat each lead with the name of the build on offer and its notes, the same as the top of the download page. It shows before and after the update.
2. **The full page.** A **What's new** link in the headline opens the changes in the current version.
3. **The files.** Changelogs, READMEs and the rest stay under **Other files**, where they can be read today.

### The headline

The top of the download page has a block for each release. The headline is the same block:

| On the download page | In MBXDist |
| --- | --- |
| Release name, build and date | Large type on the group row, always visible |
| One line about the release, such as "Newest features, less tested." | Under the name, always visible |
| The list of changes, under short headings | Opens and closes under the headline |
| Links to the full changelog | **What's new** |

- Write the notes once for each release. The download page and MBXDist both read that one copy, so they cannot differ.
- The notes belong to the version. They stay with it when it moves from Preview to Current to Previous.
- The notes are plain text with headings and list items, not a web page, so both places can show them in their own style.
- The headline belongs to the group row, such as **MBXHub**, and stays visible when the group is closed. The files stay as plain rows under it.
- MBXGo notes are part of the MBXHub notes, under their own heading, as on the page.
- TrueDat and DiffyCat are published separately and need notes of their own. The page only has a description of TrueDat today.
- The manifest carries the notes with the group. Decide how a build folder without a manifest carries them, for example in a small text file beside each group's program.
- A group without notes keeps its normal row. MBXDist does not make them up from a changelog.

### The full page

| Part | Opens | Needed first |
| --- | --- | --- |
| MBXHub, including Shell and Cast | `/changelog` on the running Hub, in the browser | Nothing. The page exists. |
| MBXGo | `CHANGELOG-mbxgo.md` from the build folder, in the file window | Nothing. The file is in the build. |
| TrueDat | `CHANGELOG.md` from its build folder, in the file window | Publishing copies the file beside `truedat.exe`. |
| MBXDist | Its own changelog, in the file window | A changelog to write and build in. |

DiffyCat and the TrueDat helpers have no changelog, so they get no link.

The Hub's page describes the version that is running, so its link appears after the update. The files can be opened before it.

### The files

The file window shows Markdown as plain text. Show headings, lists, tables and links as formatted text, with a switch back to plain. Do this without a new dependency or a browser control.

### How the Hub link appears

1. The update finishes and MusicBee starts again.
2. MBXDist finds the updated Hub's port in `%LOCALAPPDATA%\MBXHub\instances.json`, using the entry for the selected Plugins folder. One PC can run several Hubs.
3. It asks that address for `/system/version` until the Hub answers with the version just installed. It stops after two minutes.
4. The link appears. The page lists the newest version first, so it opens in the right place.

The link stays available later, not only right after an update. It is hidden while an update is running.

### When there is no Hub link

- MusicBee is closed, or the Hub does not answer.
- The Hub reports a different version from the installed file. It still runs the old build until MusicBee restarts.
- The destination is on another PC. Its Hub is not at a local address, and its port is recorded on that PC.

A missing link is never an error and never affects the update.

### Later

- Give each version on the Hub's page its own address, so the link can jump to the first version the user has not seen.
- Let the manifest name each row's changelog, so a new row needs no change in MBXDist.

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
