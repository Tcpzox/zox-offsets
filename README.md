# zox offsets

Offset tables for Zox, published automatically for **the build Roblox is
actually serving** — flags for the FastFlag editor, struct offsets for the cheat
read/write layer.

- `FFlags.json` — flag name → address (RVAs, quoted hex)
- `struct/version-<build>.json` — engine struct offsets for one build
- `latest.json` — which build is published, and the sha256 of every file
- `dumper/RbxDumperV2` — theo's own dumper, vendored (GPLv3), so the numbers can
  come from us instead of a mirror
- `dumps/<build>/` — raw dumper output, read by `ingest --from-dump`

Zox reads these directly. `settings.json` → offset source `zox` uses this repo
only; the default `all` merges it with the community mirrors.

## Dumping our own numbers (no provider)

`dumper/RbxDumperV2` is theo's dumper (offsets.imtheo.lol/docs/dumper), vendored
with `config.json` filled in. It runs against a live client, so this half happens
on a PC, not in Actions.

Two rules from that guide decide whether a dump is usable:

- **LIVE channel only.** Offsets are dumped for the LIVE client. If the client
  you dump from is on another channel, the numbers are for another build. Check
  the build printed by `deploy` against the folder the dumper writes.
- **Do not move the camera after joining the game.** Rejoin before dumping.

What this fork changes, so a Roblox update or a different game does not break it:

- The pointer globals are first looked for in the old hardcoded window
  (`0x8000000`-`0x9000000`). When an update moves them, the dumper sweeps the
  whole module outward from that window instead of printing `failed to dump`.
- The camera's position and rotation are found from the shape of its CFrame
  (unit-length, perpendicular rows, position 0x24 later), so any game works. The
  field of view is found as the pair `fov` and `1 / (2 tan(fov / 2))`. The old
  scan looked for the spawn values of one dump game.
- The client window is found by process id when its title is not `Roblox`, and
  keys that need the window size are skipped (not written as 0) when the window
  is minimized.
- Fatal scans exit with a code instead of `Press any key`, so scripts can see the
  failure.

```powershell
# once: build it (CMake + MSVC), or extract theo's release.zip here
cd dumper/RbxDumperV2
cmake -B cmake-build-release -DCMAKE_BUILD_TYPE=Release
cmake --build cmake-build-release --config Release

# every Roblox update: join the dumper game, then
cd ../..
pwsh scripts/dump.ps1 -Publish      # dump -> dumps/<build>/ -> ingest -> push
```

### Build without Visual Studio (what this repo used)

No MSVC is needed. MinGW-w64 works after two steps:

1. The `RbxDumperV2/CMakeLists.txt` has a small `if(MINGW)` block that links
   `dbghelp`, because MinGW does not pull `UnDecorateSymbolName` in by default.
2. The exe needs `libstdc++-6.dll`, `libgcc_s_seh-1.dll` and
   `libwinpthread-1.dll` next to it. Copy them from the toolchain's `bin`.

MSYS2 in a user folder (no admin) is enough:

```bash
# UCRT64 shell of an MSYS2 install
pacman -S --needed git mingw-w64-ucrt-x86_64-gcc \
    mingw-w64-ucrt-x86_64-cmake mingw-w64-ucrt-x86_64-ninja
cmake -S dumper/RbxDumperV2 -B /path/to/rbx-build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build /path/to/rbx-build --target RbxDumperV2
```

The build is out of tree, so nothing generated lands in this repository. The exe
and the three DLLs are gitignored: they are a local tool, not an artifact.

### Windows Defender blocks the prebuilt release

Defender refuses to open theo's `release.zip` ("contains a virus or potentially
unwanted software") because the dumper reads another process's memory. Build it
from source instead, which Defender does not block, or add an exclusion for this
folder.

`scripts/auto.ps1` prefers `dumps/<live build>/` and only falls back to the
upstream mirror when no own dump exists for that build. The log line says which
one it used, so a mirror table can never be mistaken for ours.

## How it updates itself

`.github/workflows/offsets.yml`, every two hours:

1. `deploy` asks Roblox's public deployment API which Windows build is live.
2. `ingest --kind all --only-new` compares that to `latest.json`. Same build →
   exit, nothing written, nothing committed.
3. Otherwise it reads **that** build's dump — our own `dumps/<build>/` when the
   PC published one, else the upstream mirror as a bootstrap — validates it, and
   writes the files above.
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

## How many flags is the right number

For `version-a6be0dc9d0dd480e` the whole public ecosystem tops out at **15,258
flags**, and this repo publishes all of them (theo's own header says "Total
Offsets: 15,261" — the three extra keys are `FFlagList.Pointer`, `ToFlag` and
`ToValue`, not flags).

Every other public mirror — `offsets.ntgetwritewatch.workers.dev` (0x108) and
`NtReadVirtualMemory` — is serving **a different build** under no version stamp
at all: 0 of the 13,233 addresses they share with theo match, and `verify`
scores their 15,119 addresses at **0.0 %** (6,374 land in read-only `.rdata`,
where a value can never take effect; 8,743 land in a section's virtual tail).
Unioning them with theo is exactly how "17,141 flag" tables are made — about
1,900 extra names that all resolve to dead addresses.

Counts of 30k+ come from dumping the **whole flag registry** (every type:
`FFlag`, `DFInt`, `FString`, …) out of a running client, not from the boolean
list any dumper publishes. That is a live-memory job, not a download.

Ours, measured against the client binary itself:

```
  writable byte, value 0/1     10770  (70.6 %)
  writable byte, other value    4437      other flag types' defaults
  read-only section                0
  section's virtual tail          51
verdict: 99.7 % of the table addresses a writable byte in this build
```

So the number to compare is not "who has more keys" — run `verify` on any table:
15,000 addresses that exist in this client beat 30,000 from last week's.

## Commands

```
dotnet run --project tools/ZoxOffsets -c Release -- deploy
dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind all --out .
dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind fflags \
    --url https://getvexor.fyi/version-<build>/fflags.json --no-write
dotnet run --project tools/ZoxOffsets -c Release -- probe <RobloxPlayerBeta.exe>
dotnet run --project tools/ZoxOffsets -c Release -- verify <RobloxPlayerBeta.exe> \
    --table FFlags.json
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

`probe --process` implements the layout vote against a running client, and now
uses the two things that made the first run come back empty: the pointer width
the process actually uses (4 bytes — the client is 32-bit, so reading 8-byte
"pointers" could never match a name), and the known dump's **bare** names as
needles (`Voxel`, not `FFlagVoxel`, which is what the registry stores). It also
scores the shift from a captured flag pointer to the value address theo
publishes, so a winning layout shows up as a near-total exact match.

Until that produces numbers, this repository publishes upstream numbers
**through** the validator, which is already stricter than the mirrors it reads
from.

## Legacy scripts

`scripts/build.ps1`, `find.ps1` and `publish.ps1` are the previous hand-run
pipeline. They still work but are not used by CI; `tools/ZoxOffsets` replaces
them.
