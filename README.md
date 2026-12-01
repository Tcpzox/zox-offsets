# zox-offsets

Offset tables for [Zox](https://github.com/Tcpzox/Zox), served as one file:

```
https://raw.githubusercontent.com/Tcpzox/zox-offsets/main/FFlags.json
```

Zox fetches this from **Settings → Offsets → Source: Custom URL…**. It is a
Roblox FastFlag offset table: flag name → where that flag's value lives in the
client, relative to the module base.

---

## The whole workflow

```pwsh
# 1. build the table (start from the table Zox already fetched, or any dump)
pwsh scripts/build.ps1 -FromZoxCache

# 2. look at it
Get-Content FFlags.json -TotalCount 12

# 3. publish: commits, pushes, then downloads the raw URL and checks it matches
pwsh scripts/publish.ps1
```

That is the loop for every Roblox update: build, publish. Nothing else.

`publish.ps1` refuses to push an empty table, creates the GitHub repo on first
run if `gh` is installed, and verifies the served file rather than assuming the
push worked.

---

## Where a table comes from

| Source | Command |
|---|---|
| The table Zox already fetched (easiest, usually correct) | `-FromZoxCache` |
| A dump file you downloaded | `-Source .\dump.json` |
| A dump URL | `-Source https://…/FFlags.json` |
| A C++ header of offsets | `-Source .\offsets.hpp` |

Published community dumps are the usual starting point (imtheo, NtRead). Their
format changes and they go dead between builds, which is the point of keeping
your own copy: one file, one URL, whatever the sources are doing today.

## Rules the scripts enforce, and why

- **Values are quoted hex, `0x`-prefixed, lowercase** — identical to the shape
  Zox writes in its own `offset_cache.json`. Zox reads JSON *strings* as hex and
  JSON *numbers* as decimal, so `"255"` means `0x255`; quoting everything removes
  that trap entirely.
- **`client_version` comes from the dump when the dump names a build.** Only a
  dump that says nothing falls back to `-Version`, and then to the client
  installed on this machine. A table labelled with the wrong build wins merges it
  should lose, and a wrong offset is written straight into the client's memory.
- **A missing flag stays missing.** Offset `0` is a real offset, so nothing is
  ever zero-filled to look complete.
- **Engine blocks are skipped.** Some dumps publish `{"FFlagOffsets": {"FFlagList":
  "0x8E1B0D0"}}` beside the real table — those are struct offsets, not flags, and
  the script never descends into them.
- **Keys are not filtered by prefix.** Zox's cache stores most entries as the
  prefix-stripped alias (`AckPaceEnabled`), and the resolver re-prefixes on
  lookup. Filtering for `FFlag*` would discard almost the whole table.

## The file

```json
{
  "metadata": {
    "client_version": "version-2c6fd5e09aaf4cfa",
    "dumped_at": "2026-12-01T17:59:18Z",
    "count": 17092,
    "source": "offset_cache.json"
  },
  "offsets": {
    "AbdmDefaultCleanupThreshold": "0x80e84d8"
  }
}
```

`metadata` is not decoration: `client_version` decides which table wins a merge,
`dumped_at` breaks ties between dumps for the same build, and `count` lets the
publish script and Zox both sanity-check the file.

A **partial** table is legitimate. Zox merges per key — its stamped keys win and
anything absent is filled from the other configured sources — so a short table
of flags you verified yourself is a valid release, not an incomplete one.

## Staying honest

- Never relabel a dump with a build it was not dumped for. That is the one
  mistake that turns this file into a crash instead of a fix.
- Keep the `source` field accurate; it is where the numbers came from.
- Offsets move with every client build. When Roblox updates, rebuild; an old
  table is not wrong for the app, but it is wrong for the game.

## Repo layout

```
FFlags.json            the table (what Zox fetches)
scripts/build.ps1      dump → FFlags.json
scripts/publish.ps1    build + commit + push + verify the served file
```

Scripts need PowerShell 7 (`pwsh`), not `powershell.exe`.
