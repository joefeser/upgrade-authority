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

## A DRAFT SCAN AND EDIT OWNERSHIP — what changed on 2026-12-20 (provisional)

Four things changed together (docs/contracts/ua-dependency-graph-v0.md §23). (1) A lockfile row
corroborates a reference row of the SAME project only — the project inventoried nearest the lock
file, for a framework that project declares, at the same revision — so an `Update` in a sibling
project is never qualified by a lock row elsewhere in the repository. (2) `ua apply` edits the
site a project's resolution goes through: a stated `Update` that sets a version, else the
reference's own override, else its own version, else the central pin; every other site is kept
and named. For a site whose operation no scan states, the checkout decides — an `Include` is a
declaration, an `Update` edits only over a base declaration it can find, anything else is
refused. (3) A scan that states operations (`project-file/0.5.0`, TraceMap draft PR #1036 —
provisional, not a merged contract) has its stated `Include` read `declared`, and every operation
it keeps for audit only (`Update`, `Remove`, guarded, unresolvable) is written as an `unqualified`
row that names its operation. Nothing disappears. `ua plan` refuses, by name, a change that names
an ecosystem other than NuGet. (4) A historical snapshot and a new snapshot of one repository may
be ingested together: a site both describe is one row, the one that states more, whichever
directory was read first. Scan files are never rewritten.

(2) was replaced later the same day. The order above was ua's guess from the rows, and it edited
sites that moved no resolved version. Which site a project's resolution goes through is now read
from the verified checkout in MSBuild's evaluation order, or refused by name — see WHICH SITE A
PROJECT RESOLVES THROUGH, below.

READ BACK TO THE AGENT: the counts and the site kinds — never package or repository names.
An apply manifest written by an older build has no `not edited:` or `audit only` note: rebuild
the manifest from the same evidence with this build first.

```powershell
# 0) the evidence — operations the scan keeps for audit only (never a consumer, never dropped)
$fx = "C:\ua-estate\fixture"
$ev = Get-Content (Join-Path $fx "input\package-evidence.v0.json") -Raw | ConvertFrom-Json
$ops = @($ev.facts | Where-Object { $_.PSObject.Properties.Name -contains 'operation' -and $_.eligibility -eq 'unqualified' })
"audit-only operations: $($ops.Count)"
$ops | Group-Object operation, operationReason | ForEach-Object { "$($_.Name): $($_.Count)" }

# 1) rows by eligibility, and which extractor stated the operation
$ev.facts | Group-Object eligibility | ForEach-Object { "$($_.Name): $($_.Count)" }
$ev.scanCoverage | Where-Object { @($_.gaps | Where-Object { $_ -like '*package operation(s)*' }).Count -gt 0 } |
  ForEach-Object { "$($_.repo) | $($_.status)" }

# 2) the plan — a change that names another ecosystem is refused by name (prints the rejection)
ua plan $fx --out .\plan.json 2>&1 | Select-String -Pattern 'names ecosystem'

# 3) the apply manifest — every site kept without an edit, and why
$m = Get-Content .\apply.v1.json -Raw | ConvertFrom-Json
$m.waves | ForEach-Object { $_.units } | Where-Object { $_.note } |
  ForEach-Object { "$($_.repo) | $($_.action) | $($_.note)" }

# 4) two snapshots of one repository ingested together — the rows a scan states, by eligibility
$ev.facts | Where-Object { $null -ne $_.operation } | Group-Object eligibility | ForEach-Object { "stated $($_.Name): $($_.Count)" }
```

Verdicts:
- `audit-only operations: 0` with `unqualified` rows present: the pinned extractor (`0.4.2`) —
  it states no operation. Nothing to do until a rescanned snapshot arrives; those rows are
  edit-site metadata and the checkout decides at apply.
- an apply unit that reads `no edit for …: every candidate site is … — Update of a package this
  project does not declare`: correct. The repository consumes the package through something the
  scan cannot see; fix = rescan with a stating extractor, or edit by hand.
- `not edited: <site> — superseded for <project> by <site>`: correct. Only the site the
  resolution goes through was edited; MSBuild gives the superseding `Update` the last word.
- `not edited: <site> — its version is superseded in the checkout by <site>`: the scan is stale
  against the checkout. Rescan; do not edit on the scan's word.
- `audit only, never consumer evidence: <site> Include (guarded)`: the declaration is
  conditional. ua does not evaluate conditions: no edit, and the repository stays a consumer
  through its own resolved row.
- with two snapshots of a repository in one ingest: `stated declared` must equal what the new
  snapshot states on its own — every such site is read from the snapshot that states it. No
  `stated` line at all while the new snapshot does state operations: the ingest ran on an older
  build, or only the historical directories were passed. Ingest again with this build.

## WHAT INGEST READS, AND WHAT IT TAKES ON TRUST (2026-12-20)

Three rules (docs/contracts/ua-dependency-graph-v0.md §25). (1) Only NuGet rows are read: a row of
another ecosystem — or one naming no ecosystem and no NuGet manifest — qualifies nothing, is counted
per repository, and is said once in that repository's coverage. (2) A reference row the scan could
not name the operation of is consumer evidence only through something of its own revision, project
and target: a resolved direct row at a known equal revision, for the one project declared where the
lock file sits, at a target that project declares; a declared reference of the same project at the
same revision; a central pin at the pin's revision. (3) Only an exact duplicate collapses: a snapshot
at another revision stays beside the first, and a repository taken at more than one revision is
`unknown` and unscheduled until one snapshot is ingested.

READ BACK TO THE AGENT: counts and condition names — never package or repository names beyond what
the operator typed.

```powershell
$fx = "C:\ua-estate\fixture"
$ev = Get-Content (Join-Path $fx "input\package-evidence.v0.json") -Raw | ConvertFrom-Json

# 0) rows by eligibility
$ev.facts | Group-Object eligibility | ForEach-Object { "$($_.Name): $($_.Count)" }

# 1) rows not read: another ecosystem, or no ecosystem and no NuGet manifest
$ev.scanCoverage | Where-Object { @($_.gaps | Where-Object { $_ -like '*not read — another ecosystem*' }).Count -gt 0 } |
  ForEach-Object { $g = @($_.gaps | Where-Object { $_ -like '*not read — another ecosystem*' }) -join ' | '; "$($_.repo) | $g" }

# 2) reference rows that stay unqualified beside a resolved direct row, and the condition that failed
$ev.scanCoverage | ForEach-Object { $_.gaps } | Where-Object { $_ -like '*does not qualify them:*' } |
  ForEach-Object { if ($_ -match 'does not qualify them: (.+)$') { $Matches[1] -split ', ' } } |
  ForEach-Object { if ($_ -match '^(.*?) \((\d+)\)$') { [pscustomobject]@{ Condition = $Matches[1]; Rows = [int]$Matches[2] } } } |
  Group-Object Condition | Sort-Object Name | ForEach-Object { "$($_.Name): $(($_.Group | Measure-Object Rows -Sum).Sum)" }

# 3) a repository whose evidence was taken at more than one revision
$ev.scanCoverage | Where-Object { @($_.gaps | Where-Object { $_ -like 'evidence taken at * revisions*' }).Count -gt 0 } |
  ForEach-Object { $g = @($_.gaps | Where-Object { $_ -like 'evidence taken at*' }) -join ' | '; "$($_.repo) | $g" }
$repo = 'svc'
$ev.facts | Where-Object repo -eq $repo | Where-Object { $_.commitSha } | Group-Object commitSha | ForEach-Object { "$($_.Name): $($_.Count)" }
```

Verdicts:
- step 1 names a repository: its scan holds rows of another ecosystem. Correct and expected for a
  mixed repository; nothing of those rows was used for NuGet. A row naming no ecosystem and no NuGet
  manifest is a scanner contract question — report it; do not hand it a kind.
- step 2 — `owner not established`: the scan declares no project, or more than one, where the lock
  file sits (a lock file in a parent directory counts as none: NuGet writes it beside its project).
  Rescan; if the scan is right, the repository is a consumer through its own lock row and no edit is
  derived from that reference.
- step 2 — `target not applicable`: the lock row is for a target the project does not declare, or
  not for the row's own target, or the scan declares no target for the project. Rescan.
- step 2 — `revision unknown or different`: the lock row and the reference row are not both at one
  stated revision. Rescan; evidence built from two snapshots cannot qualify itself.
- step 3 names a repository: two snapshots of it were ingested as one. Ingest one scan directory for
  it (the last line shows the rows per revision); the repository stays `unknown` and unscheduled and
  `ua apply --repo` refuses it until then.

## THE CHECKOUT AND `ua apply --repo` — bound before it is read (2026-12-20)

`ua apply --repo` now reads the checkout only after showing that it is the repository the evidence
describes, at the revision the evidence was taken, with nothing an edit is decided from changed
since (docs/contracts/ua-dependency-graph-v0.md §24). A checkout that cannot be shown to be that
yields no edit: exit 6, the reason on stderr, every candidate site listed, nothing written. The
same run also refuses, by site, a file that is not the revision's — missing, changed after the
snapshot, or named outside the repository.

READ BACK TO THE AGENT: the three things binding needs, then the exit code — never package or
repository names beyond what the operator typed.

```powershell
$ua = "C:\ua\UpgradeAuthority.dll"; $fx = "C:\ua-estate\fixture"; $repo = "C:\repos\svc"

# 0) why a checkout did not bind — the three things binding needs
git -C $repo rev-parse HEAD                                   # 1. the revision
git -C $repo remote get-url origin                            # 2. the repository
$relevant = '\.(csproj|vbproj|fsproj|props|targets|nuspec)$|(^|/)(global\.json|[Nn]u[Gg]et\.[Cc]onfig|packages\.config|packages\.lock\.json)$'
git -C $repo -c core.quotepath=false status --porcelain=v1 --untracked-files=all --ignored=matching |   # 3. what differs from HEAD where an edit is decided
  Where-Object { $_.Substring(3).Trim('"') -match $relevant -and -not ($_.StartsWith('!!') -and $_ -match '(^|/)(bin|obj)/') } |
  ForEach-Object { "$($_.Substring(0,2).Trim()) $($_.Substring(3).Trim('"'))" }
$ev = Get-Content (Join-Path $fx "input\package-evidence.v0.json") -Raw | ConvertFrom-Json     # the revision the evidence names
$ev.facts | Where-Object repo -eq 'svc' | Group-Object commitSha | ForEach-Object { "$($_.Name): $($_.Count)" }

# 1) apply against the checkout
dotnet $ua apply $fx --repo $repo --out C:\ua-estate\apply\svc
"exit: $LASTEXITCODE"
```

Verdicts:
- step 0 prints one revision from `rev-parse HEAD` and one group whose name equals it, and step 3
  prints nothing: the checkout binds. Any refusal after that is about a site, not the checkout.
- `error: checkout not verified — the checkout is at <a>; the evidence was taken at <b>`: the
  checkout moved since the scan. Check out `<b>`, or rescan.
- `… — the working tree differs from HEAD where an edit is decided (<file>, …)`: step 3 lists the
  same files. Commit or stash them; an untracked or ignored project file counts too.
- `… — no repository in the evidence is the one '<origin>' names` / `… has no origin remote` /
  `… is a part of a git repository, not the repository itself`: the checkout is not the scanned
  repository, or is a folder inside one. Point `--repo` at the clone.
- `… — the evidence of svc spans revisions <a>, <b>`: two snapshots of the repository were ingested
  as one (step 0's last line shows two groups). Ingest one snapshot.
- `… — the evidence of svc names no revision`: the scan carries no commit. Rescan. A repository the
  evidence names only through a lockfile row reads the same way — it is a repository of the
  evidence with no scan to bind to, not an unknown one.
- `… — the checkout is neither a git repository at a commit nor a tree with a verified snapshot
  descriptor`: an exported folder. Apply against a clone, or give the tree a `.ua-snapshot.json`
  descriptor (§24.1 — no ua command writes one yet).
- `error: stale evidence: <site> — the file does not exist in the checkout at the evidence
  revision — refused` or `… — not read — is not part of the revision …` / `differs from …`: the
  scan saw a file this commit does not hold, or does not hold that way. Rescan from a clean
  checkout; do not edit on the scan's word.
- `… — not read — the path is not a normalized repository-relative path` / `the path resolves
  outside the checkout`: the evidence names a file outside the repository. Nothing was read. Do
  not edit on it; report it to the scanner side.

## ONE RULE FOR EDITS — no verified checkout, no edit (2026-12-20)

`ua apply`, `ua update`, `ua push` and `ua export-packet` now decide what a site is the same way
(docs/contracts/ua-dependency-graph-v0.md §26). A site is an edit only when a checkout verified for
its repository at the evidence revision establishes it. Without one nothing is an edit: the
candidate sites are named as advisory, with the reason there is no checkout. This closes the gap
where `ua apply --repo` refused a site that bare `ua apply` listed as an edit and `ua update
--apply` rewrote.

What follows from it, in three lines:
- A plan, a manifest or a dry-run written without a checkout is an overview: statuses and ceilings
  are real, `edits` is empty, and every candidate site is in a note.
- `ua update --apply` writes only into a clone at the revision the evidence names, with nothing
  an edit is decided from changed. After it writes, the checkout is no longer that: commit, then
  rescan, before the next sweep.
- `ua push` reads the base branch's commit, not your working tree. A dry-run derives exactly what
  execution commits.

READ BACK TO THE AGENT: the exit code and the lines a command prints — never package or
repository names beyond what the operator typed.

```powershell
$ua = "C:\ua\UpgradeAuthority.dll"; $fx = "C:\ua-estate\fixture"; $repos = "C:\repos"; $cache = "C:\ua-estate\compat-cache"

# 0) no checkout is verified — a manifest and a sweep plan name the candidate sites; neither is an edit
dotnet $ua apply $fx --out C:\ua-estate\apply\plan
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\apply\plan\apply.v1.json -Raw | ConvertFrom-Json).waves.units | ForEach-Object { "$($_.repo) | $($_.action) | $(@($_.edits).Count) edit(s) | $($_.note)" }
dotnet $ua update $fx --repo svc --repos-root C:\no-such-root --cache $cache --out C:\ua-estate\update-plan.json
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\update-plan.json -Raw | ConvertFrom-Json).packages | ForEach-Object { "$($_.packageName) | $($_.status) | $(@($_.edits).Count) edit(s) | $($_.note)" }

# 1) the checkout verifies (the three things binding needs are in THE CHECKOUT section above): the same sites are edits, for every consumer
git -C C:\repos\svc status --porcelain --untracked-files=all
dotnet $ua apply $fx --repo C:\repos\svc --out C:\ua-estate\apply\svc
"exit: $LASTEXITCODE"
dotnet $ua update $fx --repo svc --repos-root $repos --cache $cache --out C:\ua-estate\update-plan.json
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\update-plan.json -Raw | ConvertFrom-Json).packages | ForEach-Object { "$($_.packageName) | $($_.status) | $(@($_.edits).Count) edit(s) | $($_.note)" }
dotnet $ua push $fx --repo C:\repos\svc --base main --dry-run --out C:\ua-estate\push\dry
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\push\dry\push.v1.json -Raw | ConvertFrom-Json).waves | ForEach-Object { "wave $($_.index): $($_.edits) edit(s)" }

# 2) execution: push commits on a wave branch and leaves your checkout alone; the sweep writes in the checkout
dotnet $ua push $fx --repo C:\repos\svc --base main --out C:\ua-estate\push\local
"exit: $LASTEXITCODE"
git -C C:\repos\svc for-each-ref --format='%(refname:short)' refs/heads/ua
dotnet $ua update $fx --repo svc --repos-root $repos --cache $cache --apply --out C:\ua-estate\update-applied.json
"exit: $LASTEXITCODE"
git -C C:\repos\svc status --porcelain --untracked-files=all
(Get-Content C:\ua-estate\update-applied.json -Raw | ConvertFrom-Json).packages | ForEach-Object { "$($_.packageName) | $(@($_.edits | Where-Object applied).Count) written" }

# 3) the checkout is no longer the verified one — nothing more is written until it is committed and rescanned
dotnet $ua update $fx --repo svc --repos-root $repos --cache $cache --apply
"exit: $LASTEXITCODE"
```

Verdicts:
- Step 0, both commands exit 0. The manifest's unit reads `no-edit-site | 0 edit(s)` and its note
  starts `advisory — no verified checkout for svc, no edit is derived (no checkout was given —`
  and lists `candidate sites:`. The plan's package rows keep their status and allowedMax, show
  `0 edit(s)`, and the note says `no checkout under --repos-root`. This is an overview, not a dry-run of
  an edit: nothing in it will be written.
- Step 1 prints nothing from `git status` (the checkout is clean), and the three commands exit 0
  with the same count of edits — the apply summary line, the plan's `2 edit(s)` row, the dry-run's
  `wave 1: 2 edit(s)`.
- `error: checkout not verified — the checkout is at <a>; the evidence was taken at <b>`: the
  checkout moved since the scan. Check out `<b>`, or rescan.
- `error: checkout not verified — the working tree differs from HEAD where an edit is decided
  (<file>, …)`: commit or stash the files named.
- `error: checkout not verified — '<base>' is at <a>; the evidence was taken at <b>` (push): the
  base branch moved past the scan. Point `--base` at the scanned revision's branch, or rescan.
- `error: checkout not verified — the checkout is a verified snapshot — immutable…` (sweep): an
  exported tree. `--apply` writes in a clone; a snapshot can only be planned against.
- `error: the checkout changed since it was verified — …; nothing was written`: a file changed
  between the sweep's decision and its write. Run it again on a quiet checkout.
- `refused, not edited: <site> <version> — <reason>` in a plan's note: the checkout is verified
  and does not hold the site as the evidence states it. Rescan; do not edit on the scan's word.
  `not edited: <site> — superseded for <project> by <site>`: another site of the project is the
  one its resolution goes through; no action.
- Step 2: push exits 0 and `for-each-ref` lists one `ua/wave-N/…` branch; your checkout's own
  files are untouched. The sweep then exits 0, `git status` lists the files it wrote (` M`), and
  the summary says how many were written per package (`Contoso.Core | 2 written`).
- Step 3 exits 6 with `checkout not verified — the working tree differs from HEAD where an edit
  is decided (…)`. Expected: the sweep has run. Commit, rescan, and the next sweep binds again.
  Nothing was written a second time.
- `working tree is dirty — commit or stash first` (push, exit 7) means the same thing for push:
  push never mixes with uncommitted changes.

## WHICH SITE A PROJECT RESOLVES THROUGH — read from the checkout, or refused by name (2026-12-20)

`ua apply`, `ua update` and `ua push` no longer pick a site from the rows (the first central pin,
else path then line). They read the checkout, in MSBuild's evaluation order, for the element that
sets the version in effect (docs/contracts/ua-dependency-graph-v0.md §27). Where that cannot be
read from the files, the site is refused — file, line and reason.

What follows from it, in three lines:
- An edit lands on the element that moves the resolved version: not the `Update` a
  `VersionOverride` outranks, not the declaration in whichever imported file sorts last, not the
  root pin when a nested one governs.
- A conditional reference, a package declared or pinned twice, a removed or `Target`-scoped
  declaration, an unknown SDK or an import ua cannot follow is refused by name. The repository's
  other sites are still edited.
- A central pin, or any site outside a project's own file, is edited only when every project in the
  checkout is settled for that package. One project that is not blocks that site, by name.

READ BACK TO THE AGENT: the exit code and the lines a command prints — never package or
repository names beyond what the operator typed.

Start from a fresh clone at the scanned revision, as in THE CHECKOUT AND `ua apply --repo` — not a
checkout an earlier section's step has written into.

```powershell
$ua = "C:\ua\UpgradeAuthority.dll"; $fx = "C:\ua-estate\fixture"; $repos = "C:\repos"; $cache = "C:\ua-estate\compat-cache"

# 0) which site each project resolves the package through — the edits and the note, from a clone at the scanned revision
dotnet $ua apply $fx --repo $repos\svc --out C:\ua-estate\apply\svc
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\apply\svc\apply.v1.json -Raw | ConvertFrom-Json).waves.units | ForEach-Object { "$($_.action) | $(@($_.edits).Count) edit(s) | note: $($_.note)"; $_.edits | ForEach-Object { "   $($_.kind)  $($_.path):$($_.line)  $($_.oldVersion) -> $($_.newVersion)" } }

# 1) ONE project's references made conditional, committed, and the evidence taken again at the new commit:
#    the central pin is refused by name — it may govern that project — and the other project's own site is still an edit.
#    (.NET's own file calls on both sides: UTF-8 without a BOM on every PowerShell)
$a = git -C $repos\svc rev-parse HEAD
$p = "$repos\svc\src\Api\Api.csproj"
[System.IO.File]::WriteAllText($p, ([System.IO.File]::ReadAllText($p) -replace '<ItemGroup>', '<ItemGroup Condition=" ''$(UsePackages)'' == ''true'' ">'))
git -C $repos\svc commit -qam "one project's references made conditional"
$b = git -C $repos\svc rev-parse HEAD
Copy-Item $fx C:\ua-estate\fixture-cond -Recurse
Get-ChildItem C:\ua-estate\fixture-cond -Recurse -File | ForEach-Object { [System.IO.File]::WriteAllText($_.FullName, ([System.IO.File]::ReadAllText($_.FullName) -replace $a, $b)) }
dotnet $ua apply C:\ua-estate\fixture-cond --repo $repos\svc --out C:\ua-estate\apply\svc-cond
"exit: $LASTEXITCODE"
(Get-Content C:\ua-estate\apply\svc-cond\apply.v1.json -Raw | ConvertFrom-Json).waves.units | ForEach-Object { "$($_.action) | $(@($_.edits).Count) edit(s) | note: $($_.note)"; $_.edits | ForEach-Object { "   $($_.kind)  $($_.path):$($_.line)  $($_.oldVersion) -> $($_.newVersion)" } }

# 2) evidence that does not describe the site the checkout resolves through — the run refuses, by name, and writes nothing
Copy-Item C:\ua-estate\fixture-cond C:\ua-estate\fixture-stale -Recurse
Get-ChildItem C:\ua-estate\fixture-stale -Recurse -Filter package-evidence.v0.json | ForEach-Object { [System.IO.File]::WriteAllText($_.FullName, ([System.IO.File]::ReadAllText($_.FullName) -replace '0\.9\.0', '0.9.1')) }
dotnet $ua apply C:\ua-estate\fixture-stale --repo $repos\svc --out C:\ua-estate\apply\svc-stale
"exit: $LASTEXITCODE"
"output directory there: $(Test-Path C:\ua-estate\apply\svc-stale)"
```

Verdicts:
- Step 0 exits 0 and lists two edits — the central pin one project takes its version from (`E2`)
  and the `VersionOverride` in the other project's own file (`E3`).
- Step 1 exits 0 with one edit. Its note reads
  `no edit: <file>:<line> <version> — <project>: the package's Include at <site> is conditional (Condition=…) — whether it is in effect is not established`.
  The pin is not edited; the other project's own site is.
- Step 2 exits 6, prints
  `error: stale evidence: the site <file>:<line> <version> that <project> resolves <package> through is not in the evidence — refused`,
  and writes no output directory: the scan does not describe what the checkout holds. Rescan.
- `… — the site is shared, and <project>'s use of <package> is not established (<reason>)`: more
  than one project resolves the package through a site that one of them cannot settle.
- `… no declaration of the package is in effect where the Update at <site> is evaluated`: that
  `Update` has nothing to change. `… its only declaration (<site>) is inside a Target` says why.
- `… the package is declared twice …` or `… pinned twice …`: MSBuild keeps both and NuGet resolves
  from the lowest, so no single site is the one. Remove the duplicate first.
- `… — the element names <n> packages in one element (<id>; <id>): its one version moves them all,
  and ua does not edit it`: one `Include` or `Update` lists several packages. Its version is not one
  package's to move; split the element first.
- `… — the scan states <reason> for this site and ua has no reviewed reading of it` / `… — the scan
  states guards for this site and ua has no reviewed reading of them (guards: …)`: the scan says the
  line is not a modification — a guard, a removal, an asset filter — and ua does not second-guess it,
  even where MSBuild would evaluate the line. The repository's other sites are still edited. What the
  reasons mean is the producer's contract; rescan once it changes.
- `… is conditional`, `… is not a literal`, `… uses Choose`, `… an import ua cannot follow`, `… an
  import that is not in the checkout`, `… uses an SDK ua does not read`: the repository decides its
  versions in a way ua does not read. Nothing there is edited.
- `error: stale evidence: <file>:<line> <version> — the checkout at the evidence revision names no
  <package> there — refused` (and the two beside it: the package named twice at that line, or
  another operation there than the scan states): the scan and the checkout disagree about the
  site. Rescan.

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
