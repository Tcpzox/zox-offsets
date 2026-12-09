# Runbook — publishing with no AI, no me

Everything below is a command you type. Nothing waits on an assistant.

## Once, after cloning

```powershell
# 1. the GitHub Action needs permission to push its own commits
#    github.com/Tcpzox/zox-offsets → Settings → Actions → General →
#    Workflow permissions → "Read and write permissions" → Save

# 2. check it builds and can see the live build
dotnet run --project tools/ZoxOffsets -c Release -- deploy
dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind all --no-write
```

That is the whole setup. From then on `.github/workflows/offsets.yml` runs every
two hours: new build detected → tables published → commit pushed by the bot. You
do not push anything by hand, and you do not need to watch it.

## A new build is out and you want OUR numbers

```powershell
# Roblox open, joined a game, character standing still, camera not moved
cd "D:\…\zox offsets"
pwsh scripts/update-offsets.ps1
```

That one script asks Windows for administrator, dumps, refuses a dump that is
not for the LIVE build, publishes, commits and pushes. `-DryRun` only checks the
setup. `scripts/dump.ps1` and `scripts/auto.ps1` are the two halves it calls.

Two conditions, both from theo's dumper guide:

- The client must be on the **LIVE** channel. Offsets are only dumped for LIVE,
  and some users get other builds at random. If your build does not match the
  one `deploy` prints, the dump is for a different client. Put Roblox on the
  production channel (for example with Fishstrap: Configure Settings →
  Deployment → Channel `production`, automatic change `Never`).
- Do not move the camera after you join the dumper game. If you did, rejoin
  before you run the dumper.

Two more rules for a complete table:

- **Keep the Roblox window restored.** A minimized window has no size, so
  `VisualEngine::Dimensions`, `Camera::Viewport` and `Camera::ViewportSize`
  cannot be read. The dumper then leaves those keys out and says so; Zox keeps
  its own default for them. Restore the window and dump again to get them.
- **Any game works.** The camera's position, rotation and field of view are found
  by the shape of the CFrame and the `1 / (2 tan(fov / 2))` pair, not by values
  from the dumper game. The dumper game (113264082193197) is still the most
  complete one, because its GUI, mouse and materials give the optional keys.

If the dumper exits with `!!!!! VisualEngine::Pointer failed to dump !!!!!` or
`!!!!! FakeDataModel::Pointer failed to dump !!!!!` (exit code 2 or 3), the
client has no game to read: you are not in a game, the client is still loading,
or the terminal is not elevated. Join a game, wait until your character stands,
and run again. The console and `Logs/` in the dumper's folder say why.

That dumps with `dumper/RbxDumperV2`, copies the output to `dumps/<build>/`,
validates it, writes `FFlags.json` + `struct/<build>.json` + `latest.json` and
pushes. No mirror is read.

## A new build is out and you want it now (mirror bootstrap)

```powershell
cd "D:\…\zox offsets"

dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind all --out .

git add FFlags.json latest.json struct
git commit -m "offsets: <the build id from latest.json>"
git push
```

`ingest` prints the build it published and refuses to write anything if the table
doesn't validate — in that case there is nothing to commit, and the printed reasons
say why (upstream has no dump yet = exit 3, wait; anything else = a real problem).

## Prefer your own PC instead of GitHub Actions

```powershell
pwsh scripts/auto.ps1          # one pass: ingest, commit, push
```

Hourly, unattended:

```powershell
schtasks /create /tn "Zox offsets" /sc hourly /tr "pwsh -File <full path>\scripts\auto.ps1"
schtasks /delete /tn "Zox offsets" /f     # remove it
```

## A feature is dead right after a Roblox update

Offsets are not tied to a Zox version. Zox fetches the LIVE build's table each
start, and it keeps using an older table (with a warning in the log) when no
fresh one exists yet. If features are still dead:

1. Read the log line `cheat offsets: … from …` and the build it names.
2. Compare it to `deploy`. A different build usually means the client is not on
   the LIVE channel, not that Zox is old.
3. Run `ingest --kind all --out .` once the upstream dump for that build exists.

## Checking what is live, without opening anything

```powershell
dotnet run --project tools/ZoxOffsets -c Release -- deploy      # build Roblox serves
type latest.json                                                # build we publish + sha256
```

They should match. If `deploy` is newer than `latest.json` for more than a few
hours, the upstream dump for that build probably does not exist yet — run `ingest`
by hand and read what it says.

## Is my table actually for this build?

```powershell
dotnet run --project tools/ZoxOffsets -c Release -- verify `
    "$env:LOCALAPPDATA\Roblox\Versions\version-<build>\RobloxPlayerBeta.exe" --table FFlags.json
```

Expect about `99.7 % of the table addresses a writable byte in this build`. A table
copied from a different build scores near **0 %** — its addresses land in read-only
`.rdata` (a value there can never take effect) or in a section's virtual tail. Use
it on any table you find before trusting its count: 15,000 addresses that exist in
this client beat 30,000 from another build.

## If you ever want our own numbers instead of an upstream copy

`probe --process` reads a running client (open Roblox, join a game, then):

```powershell
dotnet run --project tools/ZoxOffsets -c Release -- probe --process --known <a dump for that build>.json
```

It prints which entry layout explains the flag registry and how well it matches the
known dump. When one layout matches nearly everything, that layout becomes `scan`
and this repository stops depending on anyone else's dump. Until then the published
tables come from an upstream dump **through the validator**, which is already
stricter than the source.
