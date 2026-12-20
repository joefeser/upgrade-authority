# debug.md — estate verification commands

**LAW: every command the agent hands over lives here, not in chat. Is it in debug.md? is the correct challenge before running anything.**

## COMPAT-CACHE COLD START — the upgrade-plan layer's warm-up (2026-11-13)

The order on a fresh machine: join (estate knowledge) → probe (TFM knowledge) → view (the
worklist). The cache dir is PERMANENT warm state (like scans/) — same `--cache` path on
every verb that takes one. Step 0 assumes the estate scan already ran (C:\ua-estate\fixture
exists). `$ua` = the dotnet invocation you use elsewhere in this file.

```powershell
# 0) the join — fills usedVersions/usedByRepos/InUse for every consumed package.
#    Everything reads compat-blocked after this: that is the worklist, not an error.
dotnet $ua discover-max --join-fixture C:\ua-estate\fixture --out C:\ua-estate\compat-cache

# 1) flatten the NuGet restore cache into a folder of nupkgs (the build server's own
#    restore puts every pinned version here; -Force overwrites case-duplicate names).
#    If nothing has been restored on this machine yet, run your normal restore/build once.
New-Item -ItemType Directory -Force C:\ua-estate\nupkg-feed | Out-Null
Get-ChildItem "$env:USERPROFILE\.nuget\packages" -Recurse -Filter *.nupkg | ForEach-Object { Copy-Item $_.FullName ("C:\ua-estate\nupkg-feed\" + $_.Name) -Force }

# 1b) RE-INGEST PICKUP (2026-11-13): the repo-frameworks channel (the csproj's own
#      TargetFrameworkDeclared facts — TFM evidence with NO lockfiles and NO build output)
#      rides ingest. After pulling a new ua build, re-run the ingest with the SAME carriers
#      your scan-estate run carried (seconds — never a rescan), then re-run step 3:
dotnet $ua ingest --scans-root C:\ua-estate\scans --scope <repos-root>\repos.txt --producer C:\ua-estate\producer-evidence.v0.json --ownership C:\ua-estate\ownership.v0.json --out C:\ua-estate\fixture
#      --scope = the SAME scope file your scan-estate run used (required if you scoped the scan —
#      without it ingest re-discovers every scan child and resurrects out-of-scope caches);
#      add --archived / --delta the same way if the original run carried them)

# 2b) FEED TRUTH (2026-11-13) — the restore cache only knows what THIS machine restored;
#      ceilings capped at 15.0.10 while pins run to 15.0.27 = local-mirror blindness. The
#      feed path fetches version lists + candidate nupkgs straight from a NuGet v3 flat
#      container, probes them, and caps ceilings at feed truth. Externals now; internals at
#      work by pointing the SAME command at your Artifactory's flat-container base (both
#      runs accumulate into one cache — nothing is clobbered):
dotnet $ua discover-max --feed-url https://api.nuget.org/v3-flatcontainer/ --out C:\ua-estate\compat-cache --feed-out C:\ua-estate\feed-versions.v1.json
#      (--feed-out writes the drift feed contract — ua drift can consume the same file;
#       internals will note 'not on this feed' here — expected)

#      ARTIFACTORY (internals at work): the base is the flat-container form — the URL that
#      ends right before {id}/index.json:
#        https://<host>/artifactory/api/nuget/<repo>/flatcontainer
#      SIMPLER: paste your NuGet.config URL (the service index) — the verb resolves
#      PackageBaseAddress itself:
#      (older Artifactory v3 indexes advertise no PackageBaseAddress: the verb then
#       canary-verifies the sibling flatcontainer path itself; if that is dead too the
#      THE JFROG DOOR (proven 2026-11-13 against a real JFrog cloud trial): JFrog's NuGet
#      v3 index NEVER advertises PackageBaseAddress — the verb detects this and walks the
#      REGISTRATIONS resource instead (registration pages -> versions -> packageContent
#      downloads). Credentials ride the env vars; the same command works on nuget.org
#      (flat container) and JFrog (registrations) — the door is chosen from the index.
#       error lists the index's ACTUAL resources — paste that line and the next step
#       is named, never guessed)
#        dotnet $ua discover-max --feed-url https://<host>/artifactory/api/nuget/v3/v-nuget/index.json --out C:\ua-estate\compat-cache --feed-out C:\ua-estate\feed-versions.v1.json
#      (--feed-out = the drift feed contract — ua drift --feed reads the same truth;
#       omit it if you only drive upgrade-plan/update — they read the cache directly)
#      Credentials (if the instance requires them — env vars, never the command line):
#        $env:NUGET_FEED_USER = "<your-username>"          # password may be your Artifactory API key
#        $env:NUGET_FEED_PASSWORD = "<password-or-api-key>"
#      Failure notes now carry the REASON: 401 = credentials, 403 = no read on the repo,
#      404 = wrong base shape, transport = TLS/proxy — read the note, it names the fix.

# 2) the probe — real targetFrameworks records from the nupkg lib/** folders.
#    Never rewrites probed records; never destroys the join's back-references.
dotnet $ua discover-max --from-folder C:\ua-estate\nupkg-feed --out C:\ua-estate\compat-cache

# 3) the estate view — per TFM group x package: pins, potentialMax, allowedMax, status.

# 3b) THE SWEEP (the batch driver): every repo, one plan per repo, review/apply per repo at
#     your cadence — PER LAYER, PR MERGE, NEW VERSION (the feed is the barrier; a consumer
#     moves only to a version that is PUBLISHED, so the sweep after an internal republish +
#     merge is the one that moves the consumers):
dotnet $ua update C:\ua-estate\fixture --all-max --cache C:\ua-estate\compat-cache --pegs C:\ua-estate\pegs-master.v0.json --repos-root C:\repos --out C:\ua-estate\sweep
dotnet $ua update C:\ua-estate\fixture --all-max --cache C:\ua-estate\compat-cache --pegs C:\ua-estate\pegs-master.v0.json --repos-root C:\repos --apply --out C:\ua-estate\sweep

dotnet $ua upgrade-plan C:\ua-estate\fixture --cache C:\ua-estate\compat-cache --out C:\ua-estate\upgrade-plan.json

# IF EVERYTHING STILL READS (tfm-unknown) after the fix: does the lockfile channel carry anything?
$lf = Get-Content C:\ua-estate\fixture\input\lockfile-rows.v2.json -Raw | ConvertFrom-Json
"$($lf.repos.Count) repos in the lockfile channel; with tfm evidence: " + (($lf.repos | Where-Object { $_.rows | Where-Object { $_.tfm } } | Measure-Object).Count)
# 0 repos or 0 with tfm = the estate ships no lockfiles (or deps.json was not indexed) — the
# frameworks are then unevidenced and (tfm-unknown) is the honest state until lockfiles exist.

# READ BACK TO THE AGENT: the status counts, one line —
(Get-Content C:\ua-estate\upgrade-plan.json -Raw | ConvertFrom-Json).groups.PSObject.Properties | ForEach-Object { $_.Value } | ForEach-Object { $_.status } | Group-Object | Sort-Object Count -Descending | ForEach-Object { "$($_.Count)x $($_.Name)" }
```

Known limit while the feed input is slice 3: potentialMax only knows versions that were in
the nupkg folder (the restore cache holds what was pinned, not what is newest) — some
`current` rows are actually behind. `would-update` rows are real and safe either way: a
ceiling computed from actual TFM assets.

### LEGACY CONSUMERS — unsupported vs unknown (2026-12-18)

What it answers: for a repo on .NET Framework (`net472`, `net48`, …), which packages are
**UNSUPPORTED** there (the package ships nothing that framework can run), which are **UNKNOWN**
(the table cannot read the repo's TFM, or an asset spelling — delete that cache entry and run
`discover-max` again), and which are only **ONBOARDING** (no probed evidence yet). All three
read `compat-blocked` with `allowedMax` null and are never applied — the verdict tells you
which next step is yours. A multi-target repo (`net472;net8.0`) appears in BOTH groups of the
estate view; its repo-level verdict is its own per-repo plan under the sweep folder.

```powershell
# 1) the estate view, one line per blocked row with its verdict
dotnet $ua upgrade-plan C:\ua-estate\fixture --cache C:\ua-estate\compat-cache --pegs C:\ua-estate\pegs-master.v0.json --out C:\ua-estate\upgrade-plan.json
(Get-Content C:\ua-estate\upgrade-plan.json -Raw | ConvertFrom-Json).groups.PSObject.Properties | ForEach-Object { $tfm = $_.Name; $_.Value } | Where-Object { $_.status -eq "compat-blocked" -and $_.note } | ForEach-Object { "{0,-30} {1,-40} {2}" -f $tfm, $_.packageName, $(if ($_.note -like "unsupported on*") { "UNSUPPORTED" } elseif ($_.note -like "*unknown*") { "UNKNOWN" } else { "ONBOARDING" }) } | Sort-Object

# 2) the per-repo plans of a sweep — every UNSUPPORTED row with the assets that were checked
Get-ChildItem C:\ua-estate\sweep\*.update-plan.json | ForEach-Object { $repo = $_.BaseName -replace "\.update-plan$", ""; (Get-Content $_.FullName -Raw | ConvertFrom-Json).packages } | Where-Object { $_.status -eq "compat-blocked" -and $_.note -like "unsupported on*" } | ForEach-Object { "{0,-24} {1,-40} {2}" -f $repo, $_.packageName, $_.note }

# 3) the leak check — MUST print nothing: a blocked row never carries an edit
Get-ChildItem C:\ua-estate\sweep\*.update-plan.json | ForEach-Object { $repo = $_.BaseName; (Get-Content $_.FullName -Raw | ConvertFrom-Json).packages } | Where-Object { $_.status -eq "compat-blocked" -and @($_.edits).Count -gt 0 } | ForEach-Object { "LEAK $repo $($_.packageName)" }
```

Read them like this: UNSUPPORTED on a package the repo needs = that repo stays on its current
pin (a peg may say why) — it is a real ceiling, not a fault; UNKNOWN = something to fix first
(TFM evidence missing or a stale cache entry); ONBOARDING = run the warm-up above.

## GAP-KIND CENSUS — the extractor-change diff (2026-11-10)

What it answers: which gap kinds exist across the whole estate's scans, one line per
kind with counts. Run it after ANY extractor change (dll hash moved) and diff against
the previous run's output — that diff is the extractor's honest-change receipt.

```powershell
Get-ChildItem C:\ua-estate\scans -Directory | ForEach-Object {
  $f = Join-Path $_.FullName 'facts.ndjson'
  if (Test-Path $f) { Select-String $f -Pattern '"gapKind":\s*"([^"]+)"' -AllMatches | ForEach-Object { $_.Matches } }
} | ForEach-Object { $_.Groups[1].Value } | Group-Object | Sort-Object Count -Descending | ForEach-Object { "$($_.Count)x $($_.Name)" }
```

Expected after 0.4.7/0.4.8:
- NEW gaps = the `ci-hint-id-unevidenced` family — the hint sweep now derives identities
  for project-lane-claimed repos too, and honestly refuses the unprovable ones. Receipts,
  not failures.
- GONE gaps = duplicate-identity and spelling-variant claims collapsed to their winner
  (0.4.7's one-project-one-identity).
- An UNFAMILIAR kind = a finding — bring the kind name and one repo.

## CI-LANE GAP DETAILS — repo + kind + reason, the validity read (2026-11-10)

What it answers: for the two actionable ci-lane families, WHICH repo, WHICH refusal
shape, and the workflow file — so the operator can judge each gap valid or a hole.
Read back per line: the repo name + the message's leading clause (the refusal family).
Employer paths in the output stay on your screen — read me the family, not the paths.

```powershell
Get-ChildItem C:\ua-estate\scans -Directory | ForEach-Object {
  $repo = $_.Name
  $f = Join-Path $_.FullName 'facts.ndjson'
  if (-not (Test-Path $f)) { return }
  $m = Select-String $f -Pattern '"gapKind":\s*"(ci-hint-id-unevidenced|ci-producer-id-unevidenced)"'
  if ($m) {
    foreach ($line in @($m)) {
      try {
        $j = $line.Line | ConvertFrom-Json
        "$repo | $($j.properties.gapKind) | $($j.properties.workflowPath) | $($j.properties.message)"
      } catch { "$repo | unparseable gap line" }
    }
  }
}
```

Verdicts so far:
- ci-producer-id-unevidenced (2x): targetless pack calls — the hint-flags spec
  (`pack: "solution"`) is the designed fix; not a bug.
- ci-hint-id-unevidenced (5x): per-repo refusal families unknown until this script runs.
  Valid refusals = permanent honest gaps; a shared unexpected shape = a derivation hole.

## UNQUALIFIED DECLARATIONS — the repositories a plan no longer classifies (2026-12-19)

The scanner's project-file extractor (`project-file/0.4.2` and older) reads
`<PackageReference Include=...>` and `<PackageReference Update=...>` into one row and does not say
which it was. ua no longer reads such a row as a consumer on its own: it is edit-site metadata
until a resolved direct dependency of the same package corroborates it, or a corrected extractor
states the operation (docs/contracts/ua-dependency-graph-v0.md §21). A repository with no
lockfile, no deps.json and only project-file rows therefore reads `unknown` where an older build
read `affected`. Nothing is lost — the row is in the evidence file, and every report names it.

READ BACK TO THE AGENT: the count line, then repo | package | site for every unqualified row,
then the plan and graph lines. Employer package and repository names stay on your screen — read
me the counts and the site kinds (csproj PackageReference vs packages.config), not the names.
An older plan has no marker for this: regenerate the plan and the graph from the same evidence
with this build first, then run the read-backs.

```powershell
# 0) the evidence — every row that cannot establish consumption
$fx = "C:\ua-estate\fixture"
$ev = Get-Content (Join-Path $fx "input\package-evidence.v0.json") -Raw | ConvertFrom-Json
$uq = @($ev.facts | Where-Object { $_.eligibility -eq 'unqualified' })
"unqualified rows: $($uq.Count)"
$uq | ForEach-Object { "$($_.repo) | $($_.packageId) | $($_.path):$($_.line)" }

# 1) the coverage record per repository (its gap text carries the extractor version)
$ev.scanCoverage | Where-Object { @($_.gaps | Where-Object { $_ -like '*cannot establish consumption*' }).Count -gt 0 } |
  ForEach-Object { "$($_.repo) | $($_.status)" }

# 2) the plan — every repository classified without its rows
Select-String -Path .\plan.json -Pattern 'declaration not qualified' | ForEach-Object { $_.Line.Trim() }

# 3) the graph — the structured unknown (repository | packages)
$g = Get-Content .\dependency-graph.json -Raw | ConvertFrom-Json
$g.unknowns | Where-Object { $_.kind -eq 'declaration-unqualified' } |
  ForEach-Object { "$($_.subject) | $($_.packages -join ', ')" }
```

Verdicts:
- 0 unqualified rows: every project row sits beside a resolved direct dependency — nothing to do.
- rows in a repository that HAS a lockfile or deps.json: unexpected — the lock channel did not
  corroborate; read back whether a lockfile-rows file exists for that repository.
- rows in a repository with neither: the honest `unknown`. Fix = commit a `packages.lock.json`
  (the next scan corroborates), or wait for the corrected tracemap extractor (tracemap #1026)
  and rescan. Re-ingesting the old scan does NOT qualify the row — the old fact has no operation.
- in the sweep (`--all-max`): such a repository is listed at the end as skipped, `no live pin`;
  in the estate view (`upgrade-plan`) it is absent from the table and named in the stderr note.
  Neither is an error.

After pulling this build: re-run the ingest (step 1b above — seconds, never a rescan) so the
evidence file carries `eligibility`; an evidence file written by an older build reads as if every
project row and every central pin were unqualified. Optional: re-run the join (step 0 above) once
so the compat cache's back-references reflect live rows.

## The estate scan loop

docs/RUNBOOK.md (Part 1: scan → census → registry; Part 2: delta → plan → report →
apply → push). This file carries only ad-hoc diagnostics; the runbook carries the loop.

## PowerShell 5.1 traps (standing — all paid for live)

- `(no-match).Line` is `$null` — a collected array holds nulls that explode on method
  calls. Guard: `if ($m) { $m.Line }`.
- An array's `.Length` is its ELEMENT COUNT, not characters — `@('a','b').Substring(0,2)`
  truncates to two chars. Iterate per line.
- `-ceq` on arrays FILTERS (returns matches), it does not compare. Wrap `@(...)` and
  check `.Count`.
- `ConvertTo-Json` collapses a single-element pipeline into an object. Build entries
  explicitly (`$entries = @(); foreach ... +=`).
- `Set-Content` writes UTF-16/BOM by default — `-Encoding ascii` for machine-read files.
