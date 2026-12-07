# zox offsets

Offset tables for Zox, published automatically for **the build Roblox is
actually serving** — flags for the FastFlag editor, struct offsets for the cheat
read/write layer.

- `FFlags.json` — flag name → address (RVAs, quoted hex)
- `struct/version-<build>.json` — engine struct offsets for one build
- `latest.json` — which build is published, and the sha256 of every file

Zox reads these directly. `settings.json` → offset source `zox` uses this repo
only; the default `all` merges it with the community mirrors.

## How it updates itself

`.github/workflows/offsets.yml`, every two hours:

1. `deploy` asks Roblox's public deployment API which Windows build is live.
2. `ingest --kind all --only-new` compares that to `latest.json`. Same build →
   exit, nothing written, nothing committed.
3. Otherwise it reads the upstream dump for **that** build, validates it, and
   writes the three files above.
4. The workflow commits only when the files changed.

Exit code `3` means "upstream has no dump for this build yet" — normal for a few
hours after a Roblox update, and not a failure. The next run picks it up.

To run the same publication from a PC instead (no Actions minutes), point Task
Scheduler at `scripts/auto.ps1`.

## Setup (once per repository)

1. **The repository must be public.** Zox fetches `raw.githubusercontent.com`,
   which does not serve private repositories — a private table would simply never
   reach the app.
2. **Settings → Actions → General → Workflow permissions → Read and write.**
   Without it the scheduled run can detect a new build but cannot commit the
   tables, so it fails silently every two hours.
3. First push: `git push -u origin main`.
4. Actions → *offsets* → **Run workflow** once, to prove the loop. It either
   publishes or says the build is already current.

If the repository is renamed, update the URLs in Zox's
`OffsetCatalog` and `CheatOffsetFetcher.UrlsFor`.

## Why the numbers are validated, not just copied

A table is refused — and nothing is written at all — when any of these fail:

| Check | Why |
| --- | --- |
| `client_version` is a `version-…` id | a table without a build is a guess |
| dump's own stamp ≠ requested build | relabelling breaks the one invariant that matters |
| fewer than 100 flags / 16 struct entries | almost always a truncated download |
| every value < 256 MB | an absolute address is not an RVA |
| `FakeDataModel.Pointer`, `RealDataModel`, `Instance.ChildrenStart`, `Primitive.Position`, `VisualEngine.ViewMatrix`, `Workspace.CurrentCamera` present and non-zero | these are the keys a session cannot start without |

The last row is the difference between "a file exists" and "Zox can attach": an
old bot one published a struct table whose `VisualEngine.ViewMatrix` was the
string `"0x1B0"` in a slot the parser read as decimal, and every user got a dead
attach. Publishing refuses that class of table structurally.

`latest.json` carries a sha256 per file, so a corrupted or half-pushed table is
detectable without diffing 15,000 keys, and every file records the sources it
came from (`metadata.sources`) for the dump that produced a number.

## Commands

```
dotnet run --project tools/ZoxOffsets -c Release -- deploy
dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind all --out .
dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind fflags \
    --url https://offsets.imtheo.lol/version-<build>/fflags.json --no-write
dotnet run --project tools/ZoxOffsets -c Release -- probe <RobloxPlayerBeta.exe>
```

`ingest` accepts any community shape (nested `FFlagOffsets.FFlags`, flat maps,
HPP) and `--url a;b` merges flags from `a` and struct offsets from `b`, newest
value per key. `--no-write` validates and prints without touching a file.

## What still needs a live client

Flag names are **not** in the client binary in plaintext. `probe` on a 139 MB
`RobloxPlayerBeta.exe` finds 12 flag-like literals and **zero** pointers to them:
the engine's flag registry is decoded in memory at run time, which is why the
existing dumper is an in-game tool. So the independent producer — our own numbers
instead of an upstream copy — has to read the running process:

```
probe  →  vote on the (pointer, delta) entry layout against a known dump
scan   →  name → address for every flag
ingest →  same validation, same files, source recorded as "zox-live"
```

`probe` already implements the layout vote (it is what runs on the binary and
reports the 12/0 result above). The remaining work is the process-side reader and
a scheduled task on a machine with Roblox installed. Until then this repository
publishes upstream numbers **through** the validator, which is already stricter
than the mirrors it reads from.

## Legacy scripts

`scripts/build.ps1`, `find.ps1` and `publish.ps1` are the previous hand-run
pipeline. They still work but are not used by CI; `tools/ZoxOffsets` replaces
them.
