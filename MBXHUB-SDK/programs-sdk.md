# Programs SDK

A **program** is something MBXHub starts and watches on the computer it runs on: TrueDat, which scans the library; MBXGO, which answers the Glass Onion pages; MBXGO building its catalog; and ffmpeg. The hub keeps one record for each program and publishes the records as one list.

This document is how a client reads that list: which programs there are, whether each is installed and running, which pages belong to it, and where opening it should land. It is the companion to the [Charms SDK](charms-sdk.md), the [REST API](https://mbxhub.com/api.html) and [llms.txt](https://mbxhub.com/llms.txt). Your own hub serves the reference for the build you are talking to at `/docs`, and a terse machine-readable copy at `/llms.txt`.

## Why read the list

A client that hard-codes "MBXGO has a Track Info page at this address" is wrong the day a page is added, renamed or switched off. The list says it for the hub you are connected to:

- a menu can offer every installed program that has a page, by its title, with no program named in the client's code;
- a status view can say which programs are running without knowing how each one is started;
- a link to a program's settings can be built from the category the record names.

## The list

```
GET /system/programs
```

It is an administration route: a caller that may not administer the hub is refused. Reading it starts nothing.

```json
{
  "programs": [
    {
      "name": "truedat",
      "title": "TrueDat",
      "installed": true,
      "path": "C:\\Path\\To\\Plugins\\truedat.exe",
      "version": "1.2.3",
      "running": false,
      "pickedUp": false,
      "endsWithMusicBee": false,
      "pages": [],
      "canStart": false,
      "hasKey": false,
      "routes": ["/system/truedat/", "/review/"],
      "settingsCategory": "Truedat"
    },
    {
      "name": "mbxgo",
      "title": "MBXGO",
      "installed": true,
      "path": "C:\\Path\\To\\Plugins\\mbxgo.exe",
      "version": "1.2.3",
      "running": true,
      "startedBy": "hub",
      "startedAtUtc": "2030-01-01T12:00:00Z",
      "pickedUp": false,
      "endsWithMusicBee": true,
      "pages": [
        { "id": "info-page", "title": "Track Info", "path": "/pages/info-page.html" },
        { "id": "friends-of", "title": "Friends of", "path": "/pages/friends-of.html" }
      ],
      "home": "info-page",
      "canStart": true,
      "hasKey": true,
      "routes": ["/go/", "/docs/go"],
      "settingsCategory": "MBXGO"
    }
  ]
}
```

**A member with nothing to say is left out**, not sent as `null`. Read every member as optional except `name`, and treat a missing array as empty.

## What each member means

### Which program it is

| Member | Meaning |
|---|---|
| `name` | The program's fixed name. Use it as the key; it does not change with the language or the title. |
| `title` | The name a person reads. |
| `installed` | The hub found the program's file. `false`: everything below about running is moot, and there is nothing to open. |
| `path` | Where the file is. Left out when it is not installed. |
| `version` | What the program says its version is. Left out when it could not be read. |

### Whether it is running

| Member | Meaning |
|---|---|
| `running` | The program is running now. |
| `startedBy` | What started this run. Left out when the hub did not start it. |
| `startedAtUtc` | When this run started. Left out when the hub did not start it. |
| `pickedUp` | The run was started by an earlier MusicBee session and found still running. |
| `endsWithMusicBee` | The hub ends this run when MusicBee closes. |
| `progress` | `{ state, phase, done, total, etaSeconds }`, only while a program that reports progress is working. |
| `last` | `{ startedBy, startedAtUtc, durationMs, exitCode, outcome }`: the last run since MusicBee started. Left out when there has been none. |

`running` can be `true` with no `startedBy` and no `startedAtUtc`. That is a program somebody started by hand that the hub can tell is there: MBXGO counts as running while it is collecting questions from the hub, whoever started it. Say "running" for such an entry and give no start time. For every other program, one started outside the hub is not shown as running.

### Its pages

| Member | Meaning |
|---|---|
| `pages` | The program's pages on this hub, in the order to show them: `{ id, title, path }`. Empty when it has none. |
| `home` | The `id` of the page that opening the program lands on. Left out when it has no page to open. |

Each page is the page of a [charm](charms-sdk.md): `id` is the charm's id, `title` is its label, and `path` is where its page is served.

- **`path` is a path on this hub.** It starts with exactly one slash. Put the address you reached the hub at in front of it. Do not treat it as a complete address, and do not follow one that begins with two slashes or holds a backslash.
- **`home` always names one of `pages`.** If you find `home`, the page is in the list.
- **The pages are the program's built-in ones.** They are the pages the hub ships with for that program, in the order its record lists them. A charm file in the hub's charms folder and the charm registration setting do not change them.
- **A program can have no page.** `pages` is then empty and there is no `home`. Offer nothing to open for it.

### What the hub can do with it

| Member | Meaning |
|---|---|
| `canStart` | The hub knows how to start this program when asked. `false`: it is started only as part of something else, such as a scan. |
| `hasKey` | The program has its own key for this hub. The key itself is never in this answer. |
| `routes` | The address prefixes the program answers behind. It describes; it grants nothing and registers nothing. |
| `settingsCategory` | The settings category its settings are in. Left out when it has none. |

`canStart` says what the hub can do, not what the caller may do. Starting a program is a separate request with its own permission; see "Starting a program" below.

## Opening a program

To open a program for a person:

1. Find the entry by `name`.
2. If `installed` is `false`, say it is not installed and stop.
3. If there is no `home`, there is nothing to open. Stop.
4. Find the page in `pages` whose `id` is `home`, and open the hub's address followed by its `path`.

Whether the program is running is a separate question from whether its page opens. The hub serves the page either way.

To build a menu, show one item for each entry that is `installed` and has a `home`, in the order of the list, with `title` as its text. Read the list again when you connect; do not keep an old one as the truth for a new hub or a new build.

## Starting a program

A program whose `canStart` is `true` can be started by name. Ask first, then start.

```
GET /system/programs/{name}/start
```

`name` is the entry's `name`, spelled exactly as the list gives it. The answer is three facts:

```json
{ "may": true, "running": false, "canStart": true }
```

| Member | Meaning |
|---|---|
| `may` | This caller may start programs on this hub. |
| `running` | The program runs now. |
| `canStart` | The hub knows how to start this program when asked. |

Asking starts nothing. Offer a start button only when `may` and `canStart` are `true` and `running` is `false`. A name the hub does not have is a `404`.

```
POST /system/programs/{name}/start
```

Send no body; one that is sent is not read. The name is all a caller gives. Which file is run, and with which arguments, is the hub's own knowledge and cannot be set by a request.

| Answer | Meaning |
|---|---|
| `200` `{ "running": true }` | The program runs. Also the answer when it already ran. |
| `403` | This caller may not start programs on this hub. The answer does not depend on the name. |
| `404` `NOT_FOUND` | The hub has no program by that name. |
| `409` `CANNOT_START` | The hub does not start this program on demand. |
| `503` `NOT_STARTED` | It was asked to start and did not. The message says why; show it to the person. |

A caller may not start programs while the hub is in read-only mode, with a read-only key, from another computer when the hub's access profile is Shared LAN, or at a party unless it is the DJ. From another computer on a Shared LAN the `GET` is refused too. The `403` carries the code of the rule that refused, so show its message and do not test for one code.

After a `200`, read the list again when you need the program's state. `running` on this route and `running` in the list can differ for a moment while the hub is asking a program a question; treat the list as what to show and this route as what to ask before starting.

## What the list is not

- **It is not how a program is added.** The programs are the ones the hub is built to start. Registering a charm adds a charm, not a program.
- **It is not a permission.** Nothing in an entry lets a caller do more than it could before reading it.
- **It is not a route table.** `routes` tells a reader which addresses belong to a program. The hub answers those addresses whether or not a client reads the list.

## Reading it safely

Ignore a member you do not know, and never fail on one. An entry can gain members from one build of the hub to the next.
