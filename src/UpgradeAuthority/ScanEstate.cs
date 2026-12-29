using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace UpgradeAuthority;

// SPEC-017: ua scan-estate — one command from a repos folder to a report. Absorbs runbook §4
// Steps 1–3: freshness precondition (north-star step 1) → SHA-cached tracemap scan loop (the
// scans folder IS the cache; no database) → sidecar bootstrap (generated, never hand-written)
// → ingest → plan → report. Every skip is visible with a reason and recorded in
// scan-estate.v1.json — silence is not safety; a skip never fails the run (--allow-stale waives
// freshness, F1/F2 excepted). The scanner invocation is an internal seam so the selftest can
// drive the whole wrapper offline and deterministically.
public static class ScanEstate
{
    // per-git-invocation kill budget: a blocked credential prompt or hung remote can otherwise wedge an
    // unattended estate run forever (found live 2026-10-21 — killing the stuck git resumed the run).
    // 0 disables the timer. Override with --git-timeout <seconds>.
    public static int GitTimeoutSeconds = 120;

    // scanner-retry backoff (5s/15s: transients die on the second try without hammering the machine).
    // Test seam: the selftest replaces this with an empty array so skip/retry paths run in real time —
    // the 2026-11-08 absence-receipts case is the first coverage the retry armor ever had (the 20s
    // stall made it untestable before). Production default restored by every non-test entry point.
    internal static int[] ScanRetryDelaysMs = { 5000, 15000 };

    // every git call here is unattended: prompts disabled (fail fast) + bounded by the kill timer
    static int GitT(string cwd, string args, out string o, out string e) =>
        Push.Git(cwd, args, out o, out e, GitTimeoutSeconds, nonInteractive: true);

    public sealed class ScanRequest
    {
        public string RepoPath = "";
        public string ScanOutDir = "";
        public string HeadSha = "";
        public string[] Excludes = Array.Empty<string>();
        public string RepoName = ""; // SPEC-019 §3.2: the CANONICAL estate name — in worktree mode RepoPath is the satellite (its folder leaf is a ua hex name, never an identity)
        public bool IndexDepsJson; // pass-through flag for the real runner (stubs read RepoName/HeadSha)
        public bool IndexCiProducers; // pass-through: --index-ci-producers (ci-defined producer evidence from workflow files)
        public string? CiHintsPath; // path to ci-hints.v1.json (auto-detected in the out dir; explicit --ci-hints overrides)
        public string? ScannerStderrTail; // the real runner records tracemap's stderr tail here — a non-zero exit leaves a RECEIPT, not just a code (the 2026-10-23 moving-victim -1 hunt: stderr was read and discarded)
    }

    public sealed class CacheMeta
    {
        [JsonRequired, JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "scan-estate-cache.v2"; // SPEC-019 §6: v1/unknown ⇒ rescan
        [JsonPropertyName("exclude")] public List<string> Exclude { get; set; } = new();
        [JsonPropertyName("tracemapSha256")] public string? TracemapSha256 { get; set; }
        [JsonPropertyName("tracemapVersionsSha256")] public string? TracemapVersionsSha256 { get; set; } // extractor-version-set hash — THE cache key since 2026-10-22 (dll bytes only as fallback); null = pre-versions tracemap or stub scanner
        [JsonRequired, JsonPropertyName("staleScan")] public bool StaleScan { get; set; }
        [JsonPropertyName("depsFingerprint")] public string? DepsFingerprint { get; set; }
        [JsonPropertyName("builtRevision")] public string? BuiltRevision { get; set; }
        [JsonPropertyName("indexDepsJson")] public bool IndexDepsJson { get; set; }
        [JsonPropertyName("indexCiProducers")] public bool IndexCiProducers { get; set; }
        [JsonPropertyName("ciHintsSha256")] public string? CiHintsSha256 { get; set; }
        [JsonPropertyName("buildFreshness")] public string? BuildFreshness { get; set; } // fresh|stale|none|fresh-by-build
        [JsonPropertyName("scanMode")] public string ScanMode { get; set; } = "in-place"; // in-place|worktree
        [JsonPropertyName("trunk")] public string? Trunk { get; set; } // RESOLVED, e.g. origin/main
    }

    public sealed class ManifestEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("reason")] public string? Reason { get; set; }
        [JsonPropertyName("commitSha")] public string? CommitSha { get; set; }
        [JsonPropertyName("buildFreshness")] public string? BuildFreshness { get; set; } // SPEC-019 §5.2
    }

    // argv AFTER the assembly (the default runner prefixes the dll): scan --repo <abs> --out <dir>
    // + one --exclude <glob> per flag, in flag order. Pure — pinned by selftest.
    internal static string[] ComposeScanArgs(ScanRequest r)
    {
        var args = new List<string> { "scan", "--repo", r.RepoPath, "--out", r.ScanOutDir };
        foreach (var g in r.Excludes) { args.Add("--exclude"); args.Add(g); }
        return args.ToArray();
    }

    // The assembly is invoked directly (dotnet <dll>) — `dotnet run` recompiles per repo (runbook §4).
    // Output is captured and drained (not inherited): a child writing straight to the console would
    // bypass the --sanitized redactor. Progress comes from our own per-repo lines; failures carry rc.
    // BOTH streams must drain CONCURRENTLY: reading one to EOF before the other deadlocks a verbose
    // child once the undrained pipe fills (PR #2 Baz round 1) — the estate loop would hang mid-repo.
    static int DefaultRunner(ScanRequest r, string tracemapDll)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(tracemapDll);
        foreach (var a in ComposeScanArgs(r)) psi.ArgumentList.Add(a);
        if (r.IndexDepsJson) psi.ArgumentList.Add("--index-deps-json");
        if (r.IndexCiProducers) psi.ArgumentList.Add("--index-ci-producers"); // ci-defined producers: the lane for estates that declare nothing (found live: one IsPackable in ~130 repos)
        if (r.CiHintsPath is not null) { psi.ArgumentList.Add("--ci-hints"); psi.ArgumentList.Add(r.CiHintsPath); } // operator hints: shared workflows that mean 'this repo publishes' (sidecar auto-pickup, no flags)
        using var p = System.Diagnostics.Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        try { outTask.Wait(2000); errTask.Wait(2000); } catch { /* observation only — exit code is the contract */ }
        if (p.ExitCode != 0) r.ScannerStderrTail = TrimReason(errTask.IsCompleted ? errTask.Result : "");
        return p.ExitCode;
    }

    public static int Run(string reposRoot, string outDir, string? tracemapDll, string? scopePath,
        string? selfTeam, bool allowStale, string[] tracemapExcludes,
        string? deltaPackage, string? deltaOld, string? deltaNew, Func<ScanRequest, int>? scanner = null,
        bool updateCheckouts = false, bool worktreeMode = false, string? worktreeRoot = null, string? trunkOverride = null,
        int parallel = 2, bool build = false, bool indexDepsJson = false, string? archivedPath = null, bool indexCiProducers = false, string? ciHintsPath = null,
        bool noFetch = false, string? rescanOnly = null, bool neverFfOrPull = false, bool alwaysWorktree = false)
    {
        if (!Directory.Exists(reposRoot)) { Console.Error.WriteLine($"error: --repos-root directory not found: {reposRoot}"); return 1; }
        if (updateCheckouts && noFetch)
        { Console.Error.WriteLine("error: --no-fetch and --update-checkouts are mutually exclusive — refresh mode MUST fetch (SPEC-019: fast-forwarding against a last-known trunk would record a stale commit as a normal scan)"); return 1; }
        if (updateCheckouts && worktreeMode)
        { Console.Error.WriteLine("error: --update-checkouts and --worktree are mutually exclusive refresh modes — pick in-place refresh or isolated worktree scans"); return 1; }
        if (parallel < 1 || parallel > 64)
        { Console.Error.WriteLine("error: --parallel requires a value in 1..64"); return 1; }
        if (GitT(reposRoot, "--version", out _, out _) != 0)
        { Console.Error.WriteLine("error: git not found on PATH (required for freshness checks)"); return 1; }
        // the run header: start time + a stopwatch, so every log carries WHEN it ran and the
        // footer can state HOW LONG (live 2026-11-10, Joe: "a start time in the beginning and
        // time stats at the end along with things that are bad")
        var runStart = DateTime.UtcNow;
        var runClock = System.Diagnostics.Stopwatch.StartNew();
        Console.Error.WriteLine($"estate: scan started {runStart:u} — repos {Path.GetFullPath(reposRoot)}, out {Path.GetFullPath(outDir)}");
        // scope is read ONCE, here: the parsed form filters this run and the exact bytes are
        // snapshotted for ingest (§4.4) — a file replaced mid-run can never split the evidence
        string? scopeText = null;
        EstateScope? scope = null;
        if (scopePath is not null)
        {
            if (!File.Exists(scopePath)) { Console.Error.WriteLine($"error: --scope file not found: {scopePath}"); return 1; }
            var (canonicalScope, listErr) = Scope.ReadCanonicalText(scopePath); // plain-list carriers normalize HERE — the snapshot + fixture copy stay schema'd JSON
            if (listErr is not null) { Console.Error.WriteLine($"error: {listErr}"); return 1; }
            scopeText = canonicalScope;
            var (parsedScope, scopeErr) = Scope.ParseAndValidate(scopeText, Path.GetFileName(scopePath));
            if (scopeErr is not null) { Console.Error.WriteLine($"error: {scopeErr}"); return 5; }
            scope = parsedScope;
        }
        // --rescan-only <repo>: THE one-repo fast path (the review-caught --scope trap, done right —
        // a scoped run alone rebuilds the fixture from one repo and drops the estate's other evidence).
        // The rescan target is tracked SEPARATELY from `scope` (review r1: hijacking scope mislabeled
        // every other checkout out-of-scope, fired the INCOMPLETE warning, and lost the operator's
        // real --scope — the estate scope and the refresh selection are different concerns). Pass 1
        // gates fetch/scan eligibility on the target; the fixture phase collects the WHOLE scans tree
        // filtered by the REAL scope, with swap leftovers excluded and cache conditions validated.
        string? rescanTarget = rescanOnly;
        if (rescanTarget is not null)
        {
            if (scopePath is not null && !Scope.IsInScope(rescanTarget, scope!))
            { Console.Error.WriteLine($"error: --rescan-only {rescanTarget} is out of scope by the --scope file — the refresh target must be inside the estate scope"); return 1; }
            var rescanRepoDir = Path.Combine(Path.GetFullPath(reposRoot), rescanTarget);
            if (!Directory.Exists(rescanRepoDir))
            { Console.Error.WriteLine($"error: --rescan-only repo not found under --repos-root: {rescanTarget}"); return 1; }
            var scansTreeProbe = Path.Combine(Path.GetFullPath(outDir), "scans");
            if (Directory.Exists(scansTreeProbe))
            {
                var existingNames = Directory.GetDirectories(scansTreeProbe).Select(d => Path.GetFileName(d)).ToHashSet(StringComparer.Ordinal);
                if (!existingNames.Contains(rescanTarget))
                    Console.Error.WriteLine($"warning: --rescan-only {rescanTarget} has no cached scan yet — this pass scans it fresh; the fixture holds whatever the scans tree contains after");
            }
            Console.Error.WriteLine($"note: --rescan-only {rescanTarget} — fetching and scanning ONLY this repo; the fixture below builds from the WHOLE scoped scans tree (the estate stays whole)");
        }
        if (tracemapDll is not null && !File.Exists(tracemapDll))
        { Console.Error.WriteLine($"error: --tracemap dll not found: {tracemapDll} (build tracemap once, pass bin/Release/net10.0/tracemap.dll)"); return 1; }
        string? dllHash = null;
        string? versionsKey = null;
        if (tracemapDll is not null)
        {
            dllHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(tracemapDll))).ToLowerInvariant();
            // THE CACHE KEY (2026-10-22): the extractor-VERSION SET, not the dll bytes — reporting/export
            // changes must not invalidate cached evidence (live: every cosmetic rebuild cost a full
            // estate rescan). Fallback to the dll hash when tracemap predates the `versions` verb.
            // CONTRACT: extractor behavior changes bump their ScannerVersions constant or this key lies.
            var psiV = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{tracemapDll}\" versions") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            try
            {
                using var pV = System.Diagnostics.Process.Start(psiV)!;
                // BOTH streams drained asynchronously, timed wait, KILL on hang (review: ReadToEnd
                // blocked before the timeout could fire; undrained stderr deadlocks the pipe) —
                // a hung probe falls back to the dll hash, never hangs the estate run
                var outV = pV.StandardOutput.ReadToEndAsync();
                var errV = pV.StandardError.ReadToEndAsync();
                if (!pV.WaitForExit(10000))
                {
                    try { pV.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    throw new InvalidOperationException("versions probe timed out");
                }
                var vOut = outV.Wait(2000) ? outV.Result : "";
                _ = errV.Wait(2000) ? errV.Result : "";
                if (pV.ExitCode == 0 && vOut.TrimStart().StartsWith('{'))
                    versionsKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(vOut.ReplaceLineEndings("\n")))).ToLowerInvariant();
            }
            catch { /* pre-versions or hung tracemap: dll-hash fallback below */ }
            versionsKey ??= "dll:" + dllHash;
        }

        // PREFLIGHT (live 2026-10-21: a full 124-repo worktree pass finished its entire scan phase and
        // only THEN refused here) — bootstrap preconditions are checked BEFORE any fetch/scan, so a long
        // run can never do all of its work and stop at the last step. Reuse path is unaffected: an
        // existing ownership.v0.json needs no --self (scan-estate validates + updates it in place).
        var ownershipPathPre = Path.Combine(Path.GetFullPath(outDir), "ownership.v0.json");
        if (!File.Exists(ownershipPathPre) && selfTeam is null)
        { Console.Error.WriteLine("error: --self <teamId> is required to bootstrap ownership.v0.json (teams are never invented) — checked up front, before any scanning; pass --self once, or place an existing ownership.v0.json in the out dir"); return 1; }

        // ci-hints sidecar auto-pickup (no flags needed — NOW TRUE): <outDir>/ci-hints.v1.json enables the
        // ci producer lane BY ITSELF; explicit --ci-hints wins on the path. Before 2026-10-23 the comment
        // claimed flagless pickup but the implementation gated hints AND lane on --index-ci-producers —
        // a runbook command without the flag ran a whole pass LANE-OFF silently (ciDefined 184→0 live).
        var ciHintsResolved = ciHintsPath ?? (File.Exists(Path.Combine(Path.GetFullPath(outDir), "ci-hints.v1.json")) ? Path.Combine(Path.GetFullPath(outDir), "ci-hints.v1.json") : null);
        var ciLaneOn = indexCiProducers || ciHintsResolved is not null; // a sidecar present in the out dir IS operator intent
        indexCiProducers = ciLaneOn;
        // SNAPSHOT the hints at run start (review: the operator's mutable file could be edited and
        // restored mid-run, making facts from the edited bytes validate against the restored digest).
        // Every scan of this run reads the frozen copy; the digest is computed FROM the snapshot.
        string? ciHintsSnapshot = null;
        if (ciHintsResolved is not null)
        {
            Directory.CreateDirectory(Path.GetFullPath(outDir)); // fresh --out bootstrap: the snapshot parent must exist before the copy (review r2)
            ciHintsSnapshot = Path.Combine(Path.GetFullPath(outDir), ".ci-hints.snapshot-" + Guid.NewGuid().ToString("N")[..8]);
            File.Copy(ciHintsResolved, ciHintsSnapshot, true);
            ciHintsResolved = ciHintsSnapshot;
        }
        string? ciHintsSha = ciHintsResolved is null ? null : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ciHintsResolved))).ToLowerInvariant();
        if (ciHintsResolved is not null)
            Console.Error.WriteLine($"note: ci-hints loaded ({ciHintsResolved}) — ci producer lane ON (explicit flag or sidecar auto-pickup); shared workflows named there mean 'this repo publishes'");
        else if (!ciLaneOn)
            Console.Error.WriteLine("note: no ci-hints sidecar in the out dir and no --index-ci-producers — ci producer lane OFF");

        var scansDir = Path.Combine(Path.GetFullPath(outDir), "scans");
        Directory.CreateDirectory(scansDir);
        // ResolvedTrunk is per-repo in principle; the cache records the run's resolution basis per repo
        // via the value computed in pass 1 — captured here as the default (overridden per-repo below when
        // --trunk is set, since the override IS the resolution for every repo that accepts it).

        // ---- pass 1: eligibility, freshness, cache evaluation (fetches are the only side effect) ----
        var entries = new List<ManifestEntry>();
        var plannedScans = new List<(ManifestEntry Entry, string RepoPath, string HeadSha, bool StaleWaived, string? WorktreePath, string Freshness, string? Fingerprint, string Trunk)>();
        var freshDirs = new List<string>();
            var seenOrigins = new Dictionary<string, string>(StringComparer.Ordinal); // normalized origin -> first checkout name (case EXACT: case-sensitive servers host distinct repos at case-variant paths — a missed Windows drive-letter-case dedupe over-scans honestly; a wrong merge silently drops a repo)
        // C30 r9 / spec §2: plain-mode FETCHES parallelize (the network-bound phase); every decision
        // below stays sequential in name-ordinal order and reads only the fetched state.
        var fetched = new HashSet<string>(StringComparer.Ordinal);
        var fetchFailures = new Dictionary<string, string>(StringComparer.Ordinal);
        var fetchedVia = new Dictionary<string, string>(StringComparer.Ordinal); // repo -> the remote that actually fed this run ("origin", or a same-repository fallback twin)
        // Fetch with transport fallback: origin first; on failure, alternates that fold to the SAME
        // repository identity (live case: SSH blocked at work, an https twin remote on the same repo).
        // A repo without origin uses its single remote (warned); multiple remotes without origin stays
        // the eligibility refusal — guessing which remote is authoritative is not ours to do.
        bool FetchRepo(string repoPath, string repoName, out string err, out string via)
        {
            err = ""; via = "origin";
            if (GitT(repoPath, "config --get remote.origin.url", out var oUrl, out _) != 0)
            {
                var rs = RemotesOf(repoPath);
                if (rs.Length != 1) { err = "no origin remote"; return false; }
                via = rs[0];
                if (GitT(repoPath, $"fetch {via}", out _, out err) == 0)
                { Console.Error.WriteLine($"warning: {repoName}: no origin remote — fetched via the only remote '{via}'"); return true; }
                return false;
            }
            if (GitT(repoPath, "fetch origin", out _, out err) == 0) return true;
            foreach (var alt in RemotesOf(repoPath).Where(r => r != "origin").OrderBy(r => r, StringComparer.Ordinal))
            {
                if (GitT(repoPath, $"config --get remote.{alt}.url", out var aUrl, out _) != 0
                    || !SameRepository(oUrl, aUrl)) continue; // never cross repositories
                if (GitT(repoPath, $"fetch {alt}", out _, out var altErr) == 0)
                { err = ""; via = alt; Console.Error.WriteLine($"warning: {repoName}: origin fetch failed — fetched via '{alt}' (same repository, alternate transport)"); return true; }
                err = altErr;
            }
            return false;
        }
        if (noFetch)
            Console.Error.WriteLine("note: --no-fetch — trusting locally-known remote state (no origin contacted). Freshness is judged against the LAST-KNOWN trunk; a moved trunk reads as fresh until the next real fetch. Dev-loop flag, not an estate-truth pass.");
        if (!updateCheckouts && !worktreeMode && parallel > 1 && !noFetch)
        {
            var fetchUnits = Directory.GetDirectories(Path.GetFullPath(reposRoot))
                .Where(d => !Path.GetFileName(d).StartsWith('.'))
                .Where(d => new DirectoryInfo(d).LinkTarget is null) // C31 r10: a symlinked child is never fetched (the eligibility loop rejects it for the same reason)
                .Where(d => Scope.IsInScope(Path.GetFileName(d), scope)) // out-of-scope repos never contact their origins
                .Where(d => rescanTarget is null || Path.GetFileName(d) == rescanTarget) // --rescan-only: ONLY the target contacts its origin (review — the fast path was estate-wide)
                .Where(d => GitT(d, "rev-parse HEAD", out _, out _) == 0 && RemotesOf(d).Length > 0)
                .Where(d => UsableRemoteUrl(d)) // C34 r11: URL-less checkouts skip at eligibility, not as fetch failures
                .GroupBy(d => GitT(d, "config --get remote.origin.url", out var u34, out _) == 0 ? NormalizeOriginUrl(u34) : d, StringComparer.Ordinal) // case-EXACT like seenOrigins (fetch-optimization only — the sequential loop fetches inline anyone this phase skipped, so grouping differences can never drop a scan)
                .Select(g => g.OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).First()) // name-ordinal first-wins over one origin — SAME rule as the sequential loop (C34 r11: alternates are not fetched)
                .Select(d => (Action)(() =>
                {
                    var n30 = Path.GetFileName(d);
                    if (!FetchRepo(d, n30, out var ferr30, out var via30))
                        lock (fetchFailures) { fetchFailures[n30] = ferr30; Console.Error.WriteLine($"fetch   {n30} FAILED ({TrimReason(ferr30)})"); }
                    else lock (fetched) { fetched.Add(n30); fetchedVia[n30] = via30; Console.Error.WriteLine($"fetch   {n30}"); }
                })).ToArray();
            // the fetch phase is the quiet stretch on big estates (130 origins × network + auth) —
            // say it started, so silence reads as progress, not a hang (found on the real work run)
            Console.Error.WriteLine($"estate: fetching {fetchUnits.Length} origin(s) (parallel {parallel} — raise with --parallel; this phase prints one 'fetch' line per repo as it completes)");
            var swFetch = System.Diagnostics.Stopwatch.StartNew();
            System.Threading.Tasks.Parallel.Invoke(new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = parallel }, fetchUnits);
            Console.Error.WriteLine($"estate: fetch phase done in {swFetch.ElapsedMilliseconds / 1000.0:0.#}s — {fetched.Count} fetched, {fetchFailures.Count} failed; next: freshness per repo, then scan-or-reuse (cached scans reuse instantly; movers rescan for real)");
        }
        var rescuedTo = new Dictionary<string, string>(StringComparer.Ordinal); // Baz r2: rescue provenance rides the single canonical entry
        var pulledTo = new Dictionary<string, string>(StringComparer.Ordinal); // safe-pull provenance: name -> trunk fast-forwarded to (2026-11-08)
        void WriteManifest()
        {
            // Baz r3/r4: rescue provenance rides EVERY terminal state (reused entries, failure paths,
            // early precondition exits) — applied here, the single durable-write site
            foreach (var e2 in entries)
                if (rescuedTo.TryGetValue(e2.Name, out var rb2) && (e2.Reason is null || !e2.Reason.Contains(rb2)))
                    e2.Reason = e2.Reason is null ? $"dirty tree rescued to {rb2} before refresh" : $"{e2.Reason}; dirty tree rescued to {rb2} before refresh";
            var mf = Path.Combine(Path.GetFullPath(outDir), "scan-estate.v1.json");
            File.WriteAllText(mf, JsonSerializer.Serialize(
                new { schemaVersion = "scan-estate.v1", repos = entries }, WriteOpts).ReplaceLineEndings("\n") + "\n");
        }
        foreach (var repoPath in Directory.GetDirectories(Path.GetFullPath(reposRoot)).OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
        {
            var name = Path.GetFileName(repoPath);
            ManifestEntry Skip(string reason)
            {
                Console.Error.WriteLine($"skip   {name} ({reason})");
                return new ManifestEntry { Name = name, Status = "skipped", Reason = reason };
            }
            if (name.StartsWith('.')) { entries.Add(new ManifestEntry { Name = name, Status = "ignored", Reason = "dot-directory" }); continue; }
            // symlinked children are visible skips, never scanned: a link redirects git/scanner work
            // outside the operator's repos root (PR #2 Baz round 2) — point scan-estate at the real
            // checkout's parent, or ingest the scan dir explicitly
            if (new DirectoryInfo(repoPath).LinkTarget is not null)
            { entries.Add(Skip("symlinked directory — pass the real checkout's parent (or the scan dir to ingest explicitly)")); continue; }
            if (!Scope.IsInScope(name, scope)) { Console.Error.WriteLine($"scope  {name} (out of scope by config)"); entries.Add(new ManifestEntry { Name = name, Status = "out-of-scope" }); continue; }
            if (rescanTarget is not null && name != rescanTarget)
            {
                // --rescan-only: everything else rides its cache untouched (review: never mislabeled
                // out-of-scope). A bypassed repo with NO valid cached scan is MISSING evidence — the
                // INCOMPLETE check counts it, so a one-repo refresh can never silently publish less
                // estate than the last full pass (review r2)
                var cachedScan = Path.Combine(scansDir, name);
                // the SAME validation the fixture loop applies (review r3): files present AND the meta
                // parses AND the schema is current — a both-files-but-invalid-meta sibling is NOT
                // evidence; it counts missing so the INCOMPLETE gate can see it
                var hasCache = false;
                if (File.Exists(Path.Combine(cachedScan, "facts.ndjson")) && File.Exists(Path.Combine(cachedScan, "scan-manifest.json")) && !IsSwapDir(name))
                {
                    try
                    {
                        var probeMeta = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(Path.Combine(cachedScan, "scan-estate.json")), JsonOpts);
                        hasCache = probeMeta is not null && probeMeta.SchemaVersion == "scan-estate-cache.v2" && probeMeta.Exclude is not null;
                    }
                    catch { /* invalid meta = not evidence */ }
                }
                entries.Add(new ManifestEntry { Name = name, Status = hasCache ? "rescan-bypassed" : "rescan-bypassed-no-cache" });
                continue;
            }
            if (GitT(repoPath, "rev-parse HEAD", out var headOut, out _) != 0)
            { entries.Add(Skip("not a git repository or no commits")); continue; }
            var headSha = headOut.Trim();
            var remotesList = RemotesOf(repoPath);
            string effRemote;
            if (remotesList.Contains("origin")) effRemote = "origin";
            else if (remotesList.Length == 0)
            { entries.Add(Skip("no git remotes configured")); continue; }
            else if (remotesList.Length > 1)
            { entries.Add(Skip($"no origin remote and {remotesList.Length} remotes ({string.Join(", ", remotesList)}) — ambiguous, refusing to guess; rename the authoritative remote to origin")); continue; } // SPEC-017 §4.1 F2, still never bypassed when ambiguous
            else
            {
                effRemote = remotesList[0];
                Console.Error.WriteLine($"warning: {name}: no origin remote — treating the only remote '{effRemote}' as origin");
            }
            // alternate-checkout dedupe: name-ordinal first checkout of an origin wins (ingest's
            // deliberate-combination rule, enforced before a scan is wasted). The URL comes from
            // config --get (the raw truth): `remote get-url` ECHOES THE REMOTE NAME when the URL is
            // unset/empty, which would silently dedupe every URL-less repo onto the key "origin"
            // (PR #2 Baz round 1 — proven by the selftest's empty-URL case).
            if (GitT(repoPath, $"config --get remote.{effRemote}.url", out var urlOut, out _) != 0
                || NormalizeOriginUrl(urlOut).Length == 0)
            { entries.Add(Skip($"remote '{effRemote}' has no usable URL (alternate-checkout identity unavailable — check git remote set-url {effRemote}")); continue; }
            var normOrigin = NormalizeOriginUrl(urlOut);
            if (seenOrigins.TryGetValue(normOrigin, out var firstName))
            { entries.Add(Skip($"alternate checkout of {firstName} (same origin) — one scan per repo; pass scan dirs to ingest explicitly to combine deliberately")); continue; }
            seenOrigins[normOrigin] = name;

            // ---- refresh mode + freshness (SPEC-019 §3) ----
            string? fail = null;
            var trunk = "";
            string? worktreePath = null;
            var scanMode = worktreeMode ? "worktree" : "in-place";
            if (updateCheckouts && GitT(repoPath, "status --porcelain", out var preStatus, out _) != 0)
            { entries.Add(Skip("git status unreadable — refresh refused rather than mutate an unverifiable tree (checked before fetch)")); continue; } // Baz r13: before ANY mutation, fetch included
            if (fetchFailures.TryGetValue(name, out var fetchErr))
            { entries.Add(Skip($"fetch failed: {TrimReason(fetchErr)}")); continue; }
            if (!fetched.Contains(name) && !noFetch)
            {
                if (!FetchRepo(repoPath, name, out var ferrS, out var viaS))
                { entries.Add(Skip($"fetch failed: {TrimReason(ferrS)}")); continue; }
                fetchedVia[name] = viaS;
            }
            // trunk resolution: --trunk override (validated), else <remote>/main -> <remote>/dev; recorded RESOLVED.
            // The remote is whichever one actually fed this run — an origin-transport fallback fetches
            // ITS refs, so trunk must follow the transport or the tip would read from a stale ref.
            var remoteRef = fetchedVia.TryGetValue(name, out var fr) ? fr : effRemote;
            if (trunkOverride is not null)
            {
                if (GitT(repoPath, $"rev-parse --verify {remoteRef}/{trunkOverride}", out _, out _) != 0)
                { entries.Add(Skip($"--trunk {remoteRef}/{trunkOverride} does not exist on this repo")); continue; }
                trunk = $"{remoteRef}/{trunkOverride}";
            }
            else if (GitT(repoPath, $"rev-parse --verify {remoteRef}/main", out _, out _) == 0) trunk = $"{remoteRef}/main";
            else if (GitT(repoPath, $"rev-parse --verify {remoteRef}/dev", out _, out _) == 0) trunk = $"{remoteRef}/dev";
            else { entries.Add(Skip($"no {remoteRef}/main or {remoteRef}/dev branch (pass --trunk <branch> to override)")); continue; }

            // ---- the safe-pull gates, one place (2026-11-08, Joe's ask) ----
            // A checkout already ON the trunk branch and CLEAN fast-forwards in place by default:
            // behind checkouts stop drifting, and a pulled repo scans IN PLACE (no satellite churn —
            // the satellite it would have rebuilt every run was the symptom). Fail-closed: the flag,
            // a feature branch, detached HEAD, a dirty tree, local commits ahead (non-ff), or an
            // unreadable status all decline and fall back to today's path unchanged. Never rescues,
            // never merges (ff-only), never touches a dirty tree — rescue stays --update-checkouts's
            // explicit contract. Returns: null = PULLED (HEAD now at trunk, clean by construction);
            // "" = already at tip (nothing to do — no note, no provenance); otherwise = decline reason.
            string? TrySafePull()
            {
                if (neverFfOrPull) return "--never-ff-or-pull"; // the default does not exist; callers treat this as silent
                GitT(repoPath, "rev-parse --abbrev-ref HEAD", out var brOut, out _);
                var localTrunk = trunk[(remoteRef.Length + 1)..];
                if (brOut.Trim() != localTrunk)
                    return $"on '{brOut.Trim()}', trunk is '{localTrunk}'";
                if (GitT(repoPath, "status --porcelain", out var pullDirty, out _) != 0)
                    return "git status unreadable — pull refused rather than mutate an unverifiable tree";
                if (pullDirty.Trim().Length > 0)
                    return "working tree dirty";
                GitT(repoPath, $"rev-list --count HEAD..{trunk}", out var behindOut, out _);
                if (!int.TryParse(behindOut.Trim(), out var behind) || behind <= 0)
                    return ""; // already at tip (or the count is unreadable — F5/F6 / ff-only decide the rest)
                if (GitT(repoPath, $"merge --ff-only {trunk}", out _, out var pullFfErr) != 0)
                    return $"fast-forward refused: {TrimReason(pullFfErr)}";
                GitT(repoPath, "rev-parse HEAD", out var pulledHead, out _);
                headSha = pulledHead.Trim();
                return null;
            }

            if (worktreeMode)
            {
                // TWO INDEPENDENT DECISIONS: (1) the safe-pull — pull iff eligible (the default
                // posture freshens the checkout; --never-ff-or-pull suppresses it entirely); the pull
                // prints regardless of where the scan runs. (2) where the scan runs — in place iff the
                // checkout is verified tip content AND --always-worktree didn't claim snapshot
                // atomicity (Joe, 2026-11-09: an editor or agent touching the checkout mid-scan must
                // not mix states into the facts — the flag sends EVERY repo to a satellite, silently,
                // like the never-flag); the satellite is pristine by construction, so a scan is always
                // a point-in-time snapshot of exactly the recorded tip.
                var pullNote = TrySafePull();
                var scanInPlace = !build && !alwaysWorktree && (pullNote is null || pullNote.Length == 0);
                if (pullNote is null)
                {
                    pulledTo[name] = trunk;
                    Console.Error.WriteLine(!scanInPlace
                        ? $"pull   {name}: clean on-trunk checkout fast-forwarded to {trunk} (scan frozen on a satellite)"
                        : $"pull   {name}: clean on-trunk checkout fast-forwarded to {trunk} — scanning in place (no satellite)");
                }
                if (!scanInPlace)
                {
                    if (!alwaysWorktree && !string.IsNullOrEmpty(pullNote) && pullNote != "--never-ff-or-pull")
                        Console.Error.WriteLine($"note   {name}: no in-place scan ({pullNote}) — scanning a satellite worktree at {trunk}");
                    // at-tip ("") under the default posture: silent — it's the common case, and the
                    // scanning line itself shows the in-place shape; narrating every clean repo every
                    // run would be the noise the estate-visibility rule warns against. Declines and
                    // global flags are likewise silent-by-choice or note-with-reason above.
                    // isolated scan: a satellite at the trunk tip — the operator's checkout is never touched.
                    // All worktrees live under <worktreeRoot>/ua/ (the shared-root namespace; SPEC-019 §3.2).
                    var wtRoot = Path.Combine(Path.GetFullPath(worktreeRoot ?? Path.Combine(outDir, ".worktrees")), "ua");
                    SweepWorktreeLeftovers(repoPath, wtRoot, name);
                    // The satellite is created INSIDE the bounded worker (Codex P1): materializing N worktrees
                    // in the sequential pass would defeat --parallel's disk bound. The sha needs no satellite:
                    GitT(repoPath, $"rev-parse {trunk}", out var tipWt, out _);
                    headSha = tipWt.Trim(); // the scanned sha is the trunk tip, not the checkout HEAD
                    worktreePath = Path.Combine(wtRoot, $"{name}-PENDING"); // real path minted by the worker
                    // F5/F6 do not apply: the satellite is pristine by construction; staleScan stays false
                }
                // in-place: headSha == HEAD == tip (pulled or verified at-tip), worktreePath stays
                // null, F5/F6 satisfied by construction (clean + at tip, both verified by TrySafePull)
            }
            else if (updateCheckouts)
            {
                // Joe's script: dirty => rescue branch + commit (never silent, never dropped); then trunk + ff-only.
                if (GitT(repoPath, "status --porcelain", out var dirtyOut, out _) != 0)
                { entries.Add(Skip("git status unreadable — refresh refused rather than mutate an unverifiable tree")); continue; } // C36 r12
                if (dirtyOut.Trim().Length > 0)
                {
                    {
                        var rescueBranch = "";
                        var rescueOk = false;
                        for (var suf = 1; suf <= 15; suf++) // Baz r10: EVERY candidate is probed (incl. the last); an exhausted range is a visible refusal
                        {
                            var candidate = suf == 1 ? $"ua/rescue-{headSha[..8]}" : $"ua/rescue-{headSha[..8]}-{suf}";
                            GitT(repoPath, $"rev-parse --verify {candidate}", out var rbChk, out _);
                            if (rbChk.Trim().Length == 0) { rescueBranch = candidate; rescueOk = true; break; }
                        }
                        if (!rescueOk)
                        { entries.Add(Skip("rescue branch range exhausted (15 prior rescues at this HEAD) — clean up ua/rescue-* branches")); continue; }
                        var rcB = GitT(repoPath, $"checkout -b {rescueBranch}", out _, out _);
                        var rcA = rcB == 0 ? GitT(repoPath, "add -A", out _, out _) : 1;
                        var commitErr = ""; var rcC = rcA == 0 ? GitT(repoPath, "commit -m \"ua scan-estate rescue: preserve dirty working tree before refresh\"", out _, out commitErr) : 1;
                        if (rcB != 0 || rcA != 0 || rcC != 0)
                        { entries.Add(Skip($"dirty-tree rescue failed ({TrimReason(commitErr ?? "git error")} — identity configured? ua never invents one)")); continue; }
                        Console.Error.WriteLine($"rescue {name}: stray work committed to {rescueBranch} (find it there — never dropped)");
                        rescuedTo[name] = rescueBranch; // ONE canonical entry per repo (Baz r2): the pending entry below carries the rescue provenance
                    }
                }
                var localTrunk = trunk[(remoteRef.Length + 1)..];
                if (GitT(repoPath, $"rev-parse --verify {localTrunk}", out _, out _) != 0)
                {
                    if (GitT(repoPath, $"checkout -b {localTrunk} --track {trunk}", out _, out var coErr) != 0)
                    { entries.Add(Skip($"checkout trunk failed: {TrimReason(coErr)}")); continue; }
                }
                else if (GitT(repoPath, $"checkout {localTrunk}", out _, out var coErr) != 0)
                { entries.Add(Skip($"checkout trunk failed: {TrimReason(coErr)}")); continue; }
                GitT(repoPath, $"rev-list --count {trunk}..{localTrunk}", out var aheadOut, out _);
                if (int.TryParse(aheadOut.Trim(), out var ahead) && ahead > 0)
                { entries.Add(Skip("local commits ahead of the trunk tip — refresh refused rather than merge (rebase deliberately and re-run)")); continue; }
                if (GitT(repoPath, $"merge --ff-only {trunk}", out _, out var ffErr) != 0)
                { entries.Add(Skip($"fast-forward failed: {TrimReason(ffErr)}")); continue; }
                GitT(repoPath, "rev-parse HEAD", out var newHead, out _);
                headSha = newHead.Trim();
            }
            else
            {
                // the safe-pull default: behind + clean + on-trunk fast-forwards in place, converting
                // the 2026-10-21 "in-place skipped every behind-tip checkout" pain into a fresh scan
                var pullNote = TrySafePull();
                if (pullNote is null)
                {
                    pulledTo[name] = trunk;
                    Console.Error.WriteLine($"pull   {name}: clean on-trunk checkout fast-forwarded to {trunk} — scanning in place");
                }
                else if (pullNote.Length > 0)
                {
                    // F5/F6, always evaluated: the outcome feeds the staleScan cache rule under --allow-stale
                    GitT(repoPath, $"rev-parse {trunk}", out var tipOut, out _);
                    var tip = tipOut.Trim();
                    if (tip != headSha)
                        fail = $"HEAD {Sha7(headSha)} is not at {trunk} tip {Sha7(tip)}";
                    else if (GitT(repoPath, "status --porcelain", out var statusOut, out _) != 0 || statusOut.Trim().Length > 0)
                        fail = "working tree not clean (uncommitted or untracked changes; --allow-stale to scan anyway)";
                }
                // "" = at tip AND clean (both verified inside TrySafePull before it returns ""):
                // fail stays null exactly as F5/F6 would have concluded — fresh by construction.
                // The "--never-ff-or-pull" decline lands in the F5/F6 branch above, unchanged.
            }
            var staleWaived = fail is not null;
            if (fail is not null)
            {
                if (!allowStale) { entries.Add(Skip(fail)); continue; }
                Console.Error.WriteLine($"stale  {name} ({fail}; --allow-stale)");
            }

            // SHA + metadata cache (SPEC-017 §4.2)
            var scanDir = Path.Combine(scansDir, name);
            var manifestPath = Path.Combine(scanDir, "scan-manifest.json");
            var factsPath = Path.Combine(scanDir, "facts.ndjson");
            var hasManifest = File.Exists(manifestPath);
            var hasFacts = File.Exists(factsPath);
            if (hasFacts && !hasManifest)
            {
                Console.Error.WriteLine($"warning: {name}: cached scan has facts.ndjson but no scan-manifest.json — remove or complete it (skipped)");
                entries.Add(Skip("cached scan has facts.ndjson but no scan-manifest.json — remove or complete it"));
                continue;
            }
            // build freshness + fingerprint (in-place: computed here; worktree: none now, recorded after build/scan)
            var fingerprintNow = worktreePath is not null || !indexDepsJson ? null : DepsFingerprint(repoPath);
            var freshnessNow = InPlaceFreshness(fingerprintNow);
            CacheMeta? meta = null;
            if (hasManifest && hasFacts && File.Exists(Path.Combine(scanDir, "scan-estate.json")))
            {
                try
                {
                    var candidate = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(Path.Combine(scanDir, "scan-estate.json")), JsonOpts);
                    // hand-edited/foreign metadata must invalidate, never crash or silently reuse
                    // (PR #2 Baz round 2): wrong schemaVersion or a null exclude list ⇒ rescan
                    if (candidate is { SchemaVersion: "scan-estate-cache.v2", Exclude: not null })
                        meta = candidate;
                }
                catch (JsonException) { meta = null; } // broken metadata ⇒ rescan (safe default)
            }
            var reuse = hasManifest && hasFacts && meta is not null
                && CachedCommitSha(manifestPath) == headSha
                && meta.Exclude.SequenceEqual(tracemapExcludes)
                && (tracemapDll is null || CacheKeyMatches(meta, versionsKey, dllHash)) // versions-set key compared only when --tracemap given
                && meta.StaleScan == staleWaived // a dirty/behind scan never speaks for a clean run at the same SHA
                && meta.IndexDepsJson == indexDepsJson
                && meta.IndexCiProducers == indexCiProducers
                && Ord(meta.CiHintsSha256) == Ord(ciHintsSha)
                && ((meta.ScanMode == (worktreeMode && !pulledTo.ContainsKey(name) ? "worktree" : "in-place")) // a pulled repo scans in place THIS run; unpulled worktree repos expect satellite caches (2026-11-08 safe-pull)
                    || (!staleWaived && meta.ScanMode is "worktree" or "in-place")) // clean-tip caches speak across production modes: a pulled repo's in-place cache must reuse on later worktree runs (content is identical at a clean tip — satellite-pristine vs clean-at-tip checkout; the StaleScan clause below already gates staleness, and stale-waived runs keep the exact-mode rule, review r5 parity)
                && meta.Trunk == trunk
                && Ord(meta.BuildFreshness) == Ord(freshnessNow)
                && Ord(meta.DepsFingerprint) == Ord(fingerprintNow)
                && !build // Codex P2: --build is an explicit freshness-seeking action — it always executes (a pre-build cache match must not skip the requested build)
                && Ord(fingerprintNow) != "!truncated" && Ord(meta.DepsFingerprint) != "!truncated"; // C12 r4: sentinel-to-sentinel equality must never authorize reuse
            if (reuse)
            {
                Console.Error.WriteLine($"reuse  {name} (HEAD unchanged: {Sha7(headSha)})");
                entries.Add(new ManifestEntry
                {
                    Name = name, Status = "reused", CommitSha = headSha, BuildFreshness = meta!.BuildFreshness,
                    Reason = pulledTo.TryGetValue(name, out var ptR) ? $"checkout fast-forwarded to {ptR} in place (clean on-trunk pull)" : null, // pull provenance rides even a reused entry — the checkout MOVED this run
                });
                freshDirs.Add(scanDir);
                continue;
            }
            var pending = new ManifestEntry { Name = name, Status = "scanned", CommitSha = headSha, BuildFreshness = freshnessNow }; // confirmed (or skipped) in pass 2
            if (pulledTo.TryGetValue(name, out var ptP)) pending.Reason = $"checkout fast-forwarded to {ptP} in place (clean on-trunk pull)";
            if (rescuedTo.TryGetValue(name, out var rb)) pending.Reason = pending.Reason is null ? $"dirty tree rescued to {rb} before refresh" : $"{pending.Reason}; dirty tree rescued to {rb} before refresh";
            entries.Add(pending);
            plannedScans.Add((pending, repoPath, headSha, staleWaived, worktreePath, freshnessNow, fingerprintNow, trunk));
        }

        // ---- scan precondition: a needed scan with neither dll nor seam is a typed error ----
        if (plannedScans.Count > 0 && tracemapDll is null && scanner is null)
        {
            Console.Error.WriteLine($"error: {plannedScans.Count} repo(s) need a scan — pass --tracemap <path-to-tracemap.dll>");
            foreach (var u40 in plannedScans) { u40.Entry.Status = "skipped"; u40.Entry.BuildFreshness = null; u40.Entry.Reason = u40.Entry.Reason is null ? "scan not run (--tracemap missing)" : $"{u40.Entry.Reason}; scan not run (--tracemap missing)"; } // C40/C43 r14: rescue provenance preserved AND the missing-scanner cause appended
            WriteManifest(); // C14 r4: a rescue that already moved the operator's WIP MUST be recorded durably even on this exit
            return 1;
        }

        // ---- pass 2: execute scans in parallel (SPEC-019 §2: decisions were all made sequentially
        //      above in name-ordinal order; ONLY the work parallelizes, so outputs are N-independent) ----
        var gate = new object();
        var workerFault = false;
        int scanStarted = 0; // progress counter for the per-repo "scanning name (i/N)" lines
        var workers = plannedScans.Select(unit => (Action)(() =>
        {
            var (entry, repoPath, headSha, staleWaived, worktreePath, freshness, fingerprint, resolvedTrunk) = unit;
            var scanDir = Path.Combine(scansDir, entry.Name);
            var wtRoot = Path.GetDirectoryName(worktreePath ?? ""); // namespace dir when in worktree mode
            // hex-only satellite leaf (2026-10-21 live finding: "filename too long" — <repo-name>-<hex8>
            // added ~50 chars to every path inside the checkout and pushed deep repos past Windows
            // MAX_PATH during materialization). Matches SPEC-019 §3.2's "leaf is a ua hex name, never
            // an identity"; the canonical name rides the manifest/scan records, not the folder.
            var satellite = worktreePath is not null ? Path.Combine(wtRoot ?? "", Guid.NewGuid().ToString("N")[..8]) : null;
            try
            {
                if (worktreePath is not null)
                {
                    // bounded retry (live 2026-10-21, a machine running FOUR real-time scanners: worktree
                    // materializations failed with "fatal: Could not reset index file to revision 'HEAD'"
                    // — index locked while scanners comb fresh files; 2 short attempts lost the race on
                    // big repos, so the budget matches the FsSwap armor: 4 attempts, 0.5/1/2/4s)
                    var wtAttempts = 0; string wtErr = "";
                    var wtDelays = new[] { 500, 1000, 2000, 4000 };
                    while (wtAttempts < wtDelays.Length)
                    {
                        if (GitT(repoPath, $"worktree add --detach \"{satellite}\" {resolvedTrunk}", out _, out wtErr) == 0) break;
                        wtAttempts++;
                        if (wtAttempts < wtDelays.Length) { Console.Error.WriteLine($"warning: {entry.Name}: worktree add blocked ({TrimReason(wtErr)}) — retrying in {wtDelays[wtAttempts]}ms (scanners commonly hold fresh index files)"); System.Threading.Thread.Sleep(wtDelays[wtAttempts]); }
                    }
                    if (wtAttempts >= wtDelays.Length)
                    {
                        // the failed satellite dir may be half-materialized — prune so a rerun starts clean
                        FsSwap.TryDeleteDirQuiet(satellite);
                        GitT(repoPath, "worktree prune", out _, out _);
                        lock (gate)
                        {
                            entry.Status = "skipped";
                            entry.BuildFreshness = null; entry.Reason = $"worktree add failed: {TrimReason(wtErr)}"; // C33 r10: no build happened
                            Console.Error.WriteLine($"skip   {entry.Name} ({entry.Reason})");
                        }
                        return;
                    }
                }
                var scanTarget = satellite ?? repoPath; // the REAL satellite — worktreePath is only the PENDING marker from planning (Codex P1 r2)
                if (satellite is not null && build)
                {
                    {
                        // provably-fresh deps.json: compile the satellite at the scanned commit (§3.2)
                        var cleanStart = indexDepsJson && DepsFingerprint(satellite) is null;
                        var psiB = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetFullPath(satellite), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                        psiB.ArgumentList.Add("build");
                        psiB.ArgumentList.Add(psiB.WorkingDirectory);
                        psiB.ArgumentList.Add("--nologo");
                        using var pB = System.Diagnostics.Process.Start(psiB)!;
                        var errB = pB.StandardError.ReadToEndAsync();
                        _ = pB.StandardOutput.ReadToEndAsync();
                        pB.WaitForExit();
                        if (pB.ExitCode != 0)
                        {
                            lock (gate)
                            {
                                entry.Status = "skipped";
                                entry.BuildFreshness = null; entry.Reason = $"build failed: {TrimReason(errB.Wait(5000) ? errB.Result : "")} (--build refuses to scan without fresh evidence)"; // C27 r9: WaitForExit does not flush async reads — bounded wait
                                Console.Error.WriteLine($"skip   {entry.Name} (build failed; worktree discarded)");
                            }
                            return;
                        }
                        fingerprint = indexDepsJson ? DepsFingerprint(satellite) : null;
                        freshness = cleanStart && fingerprint is not (null or "!truncated")
                            ? "fresh-by-build" : InPlaceFreshness(fingerprint);
                    }
                }
                else if (build)
                {
                    // in-place build: only repos that passed freshness/rescue reach here
                    var psiB = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetFullPath(repoPath), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    psiB.ArgumentList.Add("build");
                    psiB.ArgumentList.Add(psiB.WorkingDirectory);
                    psiB.ArgumentList.Add("--nologo");
                    using var pB = System.Diagnostics.Process.Start(psiB)!;
                    var errB = pB.StandardError.ReadToEndAsync();
                    _ = pB.StandardOutput.ReadToEndAsync();
                    pB.WaitForExit();
                    if (pB.ExitCode != 0)
                    {
                        lock (gate)
                        {
                            entry.Status = "skipped";
                            entry.BuildFreshness = null; entry.Reason = $"build failed: {TrimReason(errB.Wait(5000) ? errB.Result : "")} (--build refuses to scan without fresh evidence)"; // C27 r9: WaitForExit does not flush async reads — bounded wait
                            Console.Error.WriteLine($"skip   {entry.Name} (build failed)");
                        }
                        return;
                    }
                    fingerprint = indexDepsJson ? DepsFingerprint(repoPath) : null; // C24 r8: no indexing => no build-output skip key stored (a stored hash would force one needless rescan on the next source-only run)
                    freshness = InPlaceFreshness(fingerprint);
                }
                else if (satellite is not null && indexDepsJson)
                {
                    // A checkout can contain tracked manifests. Compare against its
                    // actual starting bytes, but never treat them as a verified build.
                    fingerprint = DepsFingerprint(satellite);
                    freshness = InPlaceFreshness(fingerprint);
                }
                ClearLeftovers(scansDir, entry.Name);
                var tmp = Path.Combine(scansDir, "." + entry.Name + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
                var request = new ScanRequest { RepoPath = scanTarget, ScanOutDir = tmp, HeadSha = headSha, Excludes = tracemapExcludes, RepoName = entry.Name, IndexDepsJson = indexDepsJson, IndexCiProducers = indexCiProducers, CiHintsPath = (indexCiProducers ? ciHintsResolved : null) };
                Console.Error.WriteLine($"scanning {entry.Name} ({System.Threading.Interlocked.Increment(ref scanStarted)}/{plannedScans.Count}){(satellite is not null ? " [worktree]" : "")}"); // tracemap runs take real time — a start line per repo keeps an estate-sized run readable
                // BOUNDED BACKOFF RETRIES (2026-10-23, live receipts: the moving-victim race kills a random
                // repo per pass — contention/API/AV transients die on retry; the SAME armor pattern the
                // worktree-add already has, applied to the scan itself). Satellite stays across attempts;
                // every attempt's stderr tail is kept — the skip line names the last dying words.
                var rc = 0; string? lastTail = null; var scanAttempts = 0;
                var scanDelays = ScanRetryDelaysMs; // test seam: the selftest zeroes this to exercise skip/retry paths without real-time stalls
                while (true)
                {
                    request.ScannerStderrTail = null;
                    rc = scanner is not null ? scanner(request) : DefaultRunner(request, tracemapDll!);
                    if (rc == 0) break;
                    lastTail = request.ScannerStderrTail;
                    if (scanAttempts >= scanDelays.Length) break;
                    Console.Error.WriteLine($"warning: {entry.Name}: scan exited {rc} — retrying in {scanDelays[scanAttempts]}ms (transient class: contention/races/api)");
                    System.Threading.Thread.Sleep(scanDelays[scanAttempts]);
                    scanAttempts++;
                }
                // The satellite and its build outputs cease to exist on cleanup.
                if (rc == 0 && indexDepsJson && DepsFingerprint(scanTarget) != fingerprint)
                {
                    fingerprint = "!truncated";
                    freshness = "stale";
                }
                if (satellite is not null)
                {
                    // satellite lifecycle: remove what we created, only what we created (§3.2 safety rules)
                    GitT(repoPath, $"worktree remove --force \"{satellite}\"", out _, out _);
                    GitT(repoPath, "worktree prune", out _, out _);
                }
                if (rc != 0 || !File.Exists(Path.Combine(tmp, "facts.ndjson")) || !File.Exists(Path.Combine(tmp, "scan-manifest.json")))
                {
                    TryDeleteDir(tmp);
                    lock (gate)
                    {
                        entry.Status = "skipped";
                        entry.BuildFreshness = null; // C38 r12: no successful scan established freshness
                        entry.Reason = rc == 0 ? "scanner exited 0 but produced no facts.ndjson/scan-manifest.json"
                            : (lastTail is { } tail ? $"tracemap exited {rc} after {scanAttempts + 1} attempt(s): {tail}" : $"tracemap exited {rc} after {scanAttempts + 1} attempt(s)"); // the dying words ride the skip line + scan-estate.v1.json (2026-10-23: stderr was read and discarded)
                        Console.Error.WriteLine($"skip   {entry.Name} ({entry.Reason})");
                    }
                    return;
                }
                if (satellite is not null)
                {
                    // C15/C18: real scanners derive repoName/repo from the SATELLITE path (alpha-<hex8>) —
                    // an artifact of OUR orchestration, not repo identity. Parse-and-rewrite (compact JSON is
                    // real tracemap's shape; string replace missed it) so ingest identity and freshness match.
                    var leaf = Path.GetFileName(satellite);
                    var factsPath = Path.Combine(tmp, "facts.ndjson");
                    if (File.Exists(factsPath))
                    {
                        var outLines = new List<string>();
                        foreach (var line in File.ReadLines(factsPath))
                        {
                            if (string.IsNullOrWhiteSpace(line)) { outLines.Add(line); continue; }
                            try
                            {
                                var node = JsonNode.Parse(line);
                                if (node?["repo"]?.GetValue<string>() == leaf) node["repo"] = entry.Name;
                                outLines.Add(node?.ToJsonString() ?? line);
                            }
                            catch (JsonException) { outLines.Add(line); } // never rewrite what we can't parse — the scan output stands
                        }
                        File.WriteAllLines(factsPath, outLines);
                    }
                    var manifestPathW = Path.Combine(tmp, "scan-manifest.json");
                    if (File.Exists(manifestPathW))
                    {
                        try
                        {
                            var mNode = JsonNode.Parse(File.ReadAllText(manifestPathW));
                            if (mNode?["repoName"]?.GetValue<string>() == leaf) mNode["repoName"] = entry.Name;
                            // the per-repo manifest is an operator-opened file (one-repo debugging): indent it —
                            // ToJsonString() defaults to single-line (review 2026-11-10: "pretty print scan-estate
                            // and any other you missed"). Readers parse; nothing digests these bytes.
                            File.WriteAllText(manifestPathW, mNode?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
                                ?? File.ReadAllText(manifestPathW));
                        }
                        catch (JsonException) { /* unparseable manifest is the scanner's problem; left as-is */ }
                    }
                }
                var meta = new CacheMeta
                {
                    Exclude = tracemapExcludes.ToList(), TracemapSha256 = dllHash, TracemapVersionsSha256 = versionsKey, StaleScan = staleWaived,
                    DepsFingerprint = fingerprint, IndexDepsJson = indexDepsJson, IndexCiProducers = indexCiProducers, CiHintsSha256 = ciHintsSha, BuildFreshness = freshness,
                    BuiltRevision = freshness == "fresh-by-build" ? headSha : null,
                    ScanMode = worktreePath is not null ? "worktree" : "in-place",
                    Trunk = resolvedTrunk, // recorded RESOLVED so --trunk main == auto-detect (§6)
                };
                File.WriteAllText(Path.Combine(tmp, "scan-estate.json"),
                    JsonSerializer.Serialize(meta, WriteOpts).ReplaceLineEndings("\n") + "\n"); // WriteOpts (indented): the per-repo CacheMeta is operator-opened (vintage/CacheMeta debugging); readers Deserialize, never byte-compare
                var old = Path.Combine(scansDir, "." + entry.Name + ".old-" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    if (Directory.Exists(scanDir)) FsSwap.MoveDir(scanDir, old);
                    try { FsSwap.MoveDir(tmp, scanDir); }
                    catch { FsSwap.RollbackMove(old, scanDir); throw; }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"warning: {entry.Name}: scan swap failed ({ex.Message}) — cached scan left as-is");
                    FsSwap.TryDeleteDirQuiet(tmp);
                    lock (gate)
                    {
                        entry.Status = "skipped";
                        entry.BuildFreshness = null; // C35 r11
                        entry.BuildFreshness = null; entry.Reason = $"scan swap failed: {TrimReason(ex.Message)}";
                    }
                    return;
                }
                // installed — the NEW scan is live; old-snapshot cleanup can never un-install it
                FsSwap.TryDeleteDirQuiet(old);
                lock (gate)
                {
                    entry.BuildFreshness = freshness;
                    Console.Error.WriteLine($"scan   {entry.Name} ({Sha7(headSha)})");
                    freshDirs.Add(scanDir);
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    entry.Status = "skipped";
                    entry.BuildFreshness = null; // C38 r12
                    entry.Reason = $"scan worker failed: {TrimReason(ex.Message)}";
                    Console.Error.WriteLine($"skip   {entry.Name} ({entry.Reason})");
                    workerFault = true; // Baz r8: an internal fault never masquerades as a successful estate run
                }
            }
            finally
            {
                if (satellite is not null && Directory.Exists(satellite))
                {
                    GitT(repoPath, $"worktree remove --force \"{satellite}\"", out _, out _); // every exit path cleans its own satellite (Codex P1)
                    GitT(repoPath, "worktree prune", out _, out _);
                }
            }
        })).ToArray();
        if (workers.Length > 0 && parallel > 1)
            System.Threading.Tasks.Parallel.Invoke(new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = parallel }, workers);
        else
            foreach (var w in workers) w();
        if (workerFault)
        {
            WriteManifest();
            // Baz r9: a faulted run must never leave the PREVIOUS run's artifacts masquerading as current
            foreach (var stale in new[] { "fixture", "plan.json", "report.md" })
            {
                var sp = Path.Combine(Path.GetFullPath(outDir), stale);
                if (Directory.Exists(sp)) TryDeleteDir(sp);
                if (File.Exists(sp)) File.Delete(sp);
            }
            Console.Error.WriteLine("internal error: one or more scan workers faulted — estate artifacts removed (a faulted run must not present stale results); see the skip reasons in the run manifest");
            return 4;
        }

        freshDirs.Sort(StringComparer.Ordinal); // SPEC-019 §2: downstream inputs are name-ordinal regardless of worker completion order

        // ---- run manifest: written before anything downstream can fail (§4.4) ----
        WriteManifest();



        // ---- empty fresh set: typed error naming the composition, no sidecars ----
        if (freshDirs.Count == 0)
        {
            var nSkipped = entries.Count(e => e.Status == "skipped");
            var nOos = entries.Count(e => e.Status == "out-of-scope");
            var nIgn = entries.Count(e => e.Status == "ignored");
            Console.Error.WriteLine($"error: no repos to ingest (0 fresh: {nSkipped} skipped, {nOos} out-of-scope, {nIgn} ignored — see {Path.Combine(Path.GetFullPath(outDir), "scan-estate.v1.json")})");
            return 1;
        }

        // ---- sidecar bootstrap (§4.3): existing files are operator data, never overwritten ----
        var deltaPath = Path.Combine(Path.GetFullPath(outDir), "delta.json");
        var hasDelta = File.Exists(deltaPath);
        if (hasDelta)
        {
            var ignoredDeltaFlags = new[] { ("--delta-package", deltaPackage), ("--delta-old", deltaOld), ("--delta-new", deltaNew) }
                .Where(t => t.Item2 is not null).Select(t => t.Item1).ToList();
            if (ignoredDeltaFlags.Count > 0) // SPEC-017 §4.3: EVERY --delta-* flag warns and loses, never silently
                Console.Error.WriteLine($"warning: existing delta.json wins ({string.Join(" ", ignoredDeltaFlags)} ignored) — the real delta IS the real use case");
        }
        else if (deltaPackage is null && deltaOld is null && deltaNew is null)
        {
            // estate-first (live finding 2026-10-21: a full 130-repo rescan completed and THEN errored here
            // because the estate never had a delta.json): a delta-less run must finish its scans, sidecars
            // and ingest — plan/report teach their inputs on refusal, same as the piecewise commands
            Console.Error.WriteLine("note: no delta.json and no --delta-* flags — continuing delta-less (scans, sidecars and ingest complete; plan/report/apply need a delta later — see README 'Where the delta comes from')");
        }
        else
        {
            var missing = new[] { ("--delta-package", deltaPackage), ("--delta-old", deltaOld), ("--delta-new", deltaNew) }
                .Where(t => t.Item2 is null).Select(t => t.Item1).ToList();
            if (missing.Count > 0)
            { Console.Error.WriteLine($"error: missing {string.Join(" ", missing)} — required to template delta.json (or place your own delta.json in the out dir)"); return 1; }
            Program.WriteArtifactFile(deltaPath, JsonSerializer.Serialize(new DeltaFile
            {
                Version = "package-delta.v1",
                SourceRepo = "https://example.invalid/x.git",
                SourceCommitSha = new string('0', 40),
                Changes = new List<DeltaChange> { new() { Id = "bootstrap", PackageName = deltaPackage!, Ecosystem = "nuget", ChangeType = "updated", OldVersion = deltaOld!, NewVersion = deltaNew! } },
            }, WriteOpts).ReplaceLineEndings("\n") + "\n"); // atomic: a truncated bootstrap sidecar would be sacred-but-unparseable forever
            Console.Error.WriteLine($"note: templated delta.json ({deltaPackage} {deltaOld} → {deltaNew}) — swap in your real delta when ready");
            hasDelta = true;
        }
        string? deltaPkgName = null;
        if (hasDelta)
        {
            DeltaFile delta;
            try { delta = JsonSerializer.Deserialize<DeltaFile>(File.ReadAllText(deltaPath), JsonOpts) ?? throw new JsonException(); }
            catch (JsonException ex) { Console.Error.WriteLine($"error: malformed delta file {deltaPath}: {ex.Message}"); return 1; }
            if (delta.Changes is null)
            { Console.Error.WriteLine($"error: malformed delta file {deltaPath}: changes is null — a delta with no changes must not exist at all"); return 1; } // valid JSON, null list (PR #2 Baz round 2): typed error, never an uncaught NRE
            if (delta.Changes.Count != 1)
            { Console.Error.WriteLine($"error: delta.json must contain exactly one change (found {delta.Changes.Count}); single-change planning only in V0 (SPEC-003 §1a)"); return 1; }
            deltaPkgName = delta.Changes[0].PackageName;
            if (deltaPackage is not null && deltaPackage != deltaPkgName)
            { Console.Error.WriteLine($"error: --delta-package {deltaPackage} differs from the existing delta.json target {deltaPkgName}"); return 1; }
        }

        var producerPath = Path.Combine(Path.GetFullPath(outDir), "producer-evidence.v0.json");
        if (!File.Exists(producerPath))
        {
            Program.WriteArtifactFile(producerPath, JsonSerializer.Serialize(new ProducerEvidence // atomic — same truncated-bootstrap reasoning as delta.json
            {
                SchemaVersion = "producer-evidence.v0",
                ExternalPackages = deltaPkgName is null ? new List<ExternalPackage>() : new List<ExternalPackage> { new() { PackageId = deltaPkgName } },
            }, WriteOpts).ReplaceLineEndings("\n") + "\n");
            Console.Error.WriteLine(deltaPkgName is null
                ? "note: templated producer-evidence.v0 (empty — no delta to seed it with) — extend externalPackages for other public-feed packages"
                : $"note: templated producer-evidence.v0 (externalPackages lists the delta target {deltaPkgName}) — extend it for other public-feed packages");
        }
        else
            Console.Error.WriteLine("note: existing producer-evidence.v0 reused — edit externalPackages if the delta target changed");

        var ownershipPath = Path.Combine(Path.GetFullPath(outDir), "ownership.v0.json");
        // --rescan-only: the sidecar + fixture phases see the WHOLE scans tree, not just this run's
        // fresh dir — the estate stays whole (one repo refreshed, the rest read from their cached scans)
        if (rescanOnly is not null)
        {
            // whole scans tree, REAL-scope filtered, swap leftovers excluded, cache conditions
            // validated per repo (review r1: the bypassed dirs must pass the same option check
            // pass 1 applies — a stale-condition cache would publish a mixed-condition fixture)
            var freshSet = freshDirs.ToHashSet(StringComparer.Ordinal);
            var freshKeys = new HashSet<string>(StringComparer.Ordinal);
            var acceptedKeys = new HashSet<string>(StringComparer.Ordinal); // repo keys already riding the fixture (accepted-cache dedup, review r7)
            foreach (var fd in freshDirs) foreach (var k in Ingest.EnumerateRepoKeys(new[] { fd })) freshKeys.Add(k);
            static string[]? RepoKeysOfScanDir(string dir)
            {
                try { var ks = Ingest.EnumerateRepoKeys(new[] { dir }); return ks.Count > 0 ? ks.ToArray() : null; }
                catch { return null; }
            }
            var allScanDirs = new List<string>();
            var staleCondition = new List<string>();
            foreach (var d in Directory.GetDirectories(Path.Combine(Path.GetFullPath(outDir), "scans"))
                .Where(d => !IsSwapDir(Path.GetFileName(d)))
                .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
            {
                var fname = Path.GetFileName(d);
                if (scope is not null && !Scope.IsInScope(fname, scope)) continue; // the operator's real scope governs the fixture (review)
                if (!File.Exists(Path.Combine(d, "facts.ndjson")) || !File.Exists(Path.Combine(d, "scan-manifest.json"))) continue;
                if (freshSet.Contains(d)) { allScanDirs.Add(d); continue; }
                CacheMeta? cachedMeta = null;
                try { cachedMeta = JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(Path.Combine(d, "scan-estate.json")), JsonOpts); } catch { }
                var conditionOk = cachedMeta is not null
                    && cachedMeta.SchemaVersion == "scan-estate-cache.v2" // the pass-1 reader's checks, replayed (review r2: a v1/unknown cache or null Exclude must SKIP, never throw)
                    && cachedMeta.Exclude is not null
                    && cachedMeta.Exclude.SequenceEqual(tracemapExcludes)
                    && (tracemapDll is null || CacheKeyMatches(cachedMeta, versionsKey, dllHash))
                    && cachedMeta.IndexDepsJson == indexDepsJson
                    && (!indexDepsJson || ((HasContentFingerprint(cachedMeta.DepsFingerprint) ||
                            (cachedMeta.DepsFingerprint is null && cachedMeta.BuildFreshness == "none")) &&
                        (worktreeMode || (Directory.Exists(Path.Combine(reposRoot, fname)) &&
                            DepsFingerprint(Path.Combine(reposRoot, fname)) == cachedMeta.DepsFingerprint))))
                    && cachedMeta.IndexCiProducers == indexCiProducers
                    && Ord(cachedMeta.CiHintsSha256) == Ord(ciHintsSha)
                    && cachedMeta.ScanMode == (worktreeMode ? "worktree" : "in-place")
                    && (trunkOverride is null || (Ord(cachedMeta.Trunk).Split('/', 2) is { Length: 2 } parts && parts[1] == trunkOverride)); // RESOLVED form "<remote>/<branch>": strip the remote, compare the WHOLE branch (review r5: suffix form accepted feature/release for --trunk release; equality form rejected same-trunk — both wrong, exact-branch is right)
                    // stale-waiver parity with pass-1 reuse (review r5): a cache recorded under --allow-stale
                    // (dirty/behind checkout) never rides a rescan-only fixture unless THIS run waives too
                    if (cachedMeta is { StaleScan: true } && !allowStale) { staleCondition.Add(fname); continue; } // null-safe pattern (cachedMeta may be null; conditionOk below handles that case too)
                if (!conditionOk) { staleCondition.Add(fname); continue; }
                // (review r3) dedup against the refreshed repo: two checkouts of one origin — the
                // full pass cached only the name-ordinal first; a --rescan-only on the OTHER
                // refreshes it, and the OLD first-checkout cache would ride alongside it (both
                // ingest to one repo key — conflicting evidence). The fresh scan wins; same-key
                // cached dirs are skipped loudly.
                // auto-selection parity (review r6): an estate cached with --trunk release refreshed
                // WITHOUT the flag must not ride release caches while the target auto-resolves main/dev.
                // Resolve the bypassed repo's trunk the normal way and compare against the cached one.
                if (trunkOverride is null && cachedMeta is { Trunk: { } cachedTrunk })
                {
                    var bypassRepo = Path.Combine(Path.GetFullPath(reposRoot), fname);
                    var remotesB = RemotesOf(bypassRepo);
                    var effRemoteB = remotesB.Contains("origin") ? "origin" : remotesB.Length == 1 ? remotesB[0] : "";
                    if (effRemoteB.Length == 0) { staleCondition.Add(fname); continue; } // no/ambiguous remote: cannot prove the trunk — skip rather than guess
                    var autoTrunk = "";
                    if (GitT(bypassRepo, $"rev-parse --verify {effRemoteB}/main", out _, out _) == 0) autoTrunk = $"{effRemoteB}/main";
                    else if (GitT(bypassRepo, $"rev-parse --verify {effRemoteB}/dev", out _, out _) == 0) autoTrunk = $"{effRemoteB}/dev";
                    if (autoTrunk.Length == 0) { staleCondition.Add(fname); continue; }
                    // same-repository fallback remotes (review r7): a cache stored as https/main with
                    // origin/main available is COMPATIBLE when https folds to the same repository as
                    // origin — compare the BRANCH exactly + the cached remote's repository identity,
                    // never the transport name (the live SSH-blocked shape)
                    // strip the CONFIGURED remote name, not "everything before the first slash" —
                    // a remote named upstream/team stores upstream/team/main (git accepts slash
                    // remote names; Split('/',2) compared "team/main" against "main": review r8)
                    var cachedBranch = remotesB.FirstOrDefault(r => cachedTrunk.StartsWith(r + "/", StringComparison.Ordinal)) is { } cr ? cachedTrunk[(cr.Length + 1)..] : null;
                    var autoBranch = autoTrunk.StartsWith(effRemoteB + "/", StringComparison.Ordinal) ? autoTrunk[(effRemoteB.Length + 1)..] : autoTrunk;
                    if (cachedBranch is not null)
                    {
                        var branchMatches = cachedBranch == autoBranch;
                        var cachedRemote = remotesB.FirstOrDefault(r => cachedTrunk.StartsWith(r + "/", StringComparison.Ordinal))!;
                        var sameRepo = cachedRemote == effRemoteB;
                        if (!sameRepo)
                        {
                            // fold the cached remote's identity against the auto remote's URL
                            if (GitT(bypassRepo, $"config --get remote.{cachedRemote}.url", out var cachedUrl, out _) == 0
                                && GitT(bypassRepo, $"config --get remote.{effRemoteB}.url", out var autoUrl, out _) == 0)
                                sameRepo = SameRepository(cachedUrl.Trim(), autoUrl.Trim());
                        }
                        if (!branchMatches || !sameRepo)
                        { staleCondition.Add(fname); continue; }
                    }
                    else if (cachedTrunk != autoTrunk)
                    { staleCondition.Add(fname); continue; }
                }
                if (rescanTarget is not null && fname != rescanTarget && RepoKeysOfScanDir(d) is { } keys)
                {
                    if (freshKeys.Overlaps(keys))
                    { Console.Error.WriteLine($"warning: {fname}: cached scan resolves to the same repository as the refreshed {rescanTarget} (two checkouts of one origin) — fresh evidence wins, the sibling cache is skipped"); continue; }
                    // accepted-cache dedup (review r7): two BYPASSED caches of one repository would
                    // both ride (conflicting facts in ingest) — the name-ordinal FIRST wins (the
                    // pass-1 seenOrigins precedent); later same-key caches skip loudly
                    if (keys.Any(k => acceptedKeys.Contains(k)))
                    { Console.Error.WriteLine($"warning: {fname}: cached scan resolves to a repository already accepted from another checkout — the first (name-ordinal) wins, this cache is skipped"); continue; }
                    foreach (var k in keys) acceptedKeys.Add(k);
                }
                allScanDirs.Add(d);
            }
            if (staleCondition.Count > 0)
                Console.Error.WriteLine($"warning: {staleCondition.Count} cached scan(s) skipped from the --rescan-only fixture (cache conditions differ from this run's options — a full pass re-keys them): {string.Join(", ", staleCondition.Take(3))}{(staleCondition.Count > 3 ? $" (+{staleCondition.Count - 3} more)" : "")}");
            // downgrade manifest entries whose cache the collection REJECTED (condition mismatch,
            // same-origin dup): they are NOT evidence and the tally must count them missing —
            // otherwise "N reused" includes ghosts and INCOMPLETE stays silent (review r4)
            var inFixture = allScanDirs.Select(d => Path.GetFileName(d)).ToHashSet(StringComparer.Ordinal);
            foreach (var ent in entries)
                if (ent.Status == "rescan-bypassed" && !inFixture.Contains(ent.Name))
                    ent.Status = "rescan-bypassed-no-cache";
            WriteManifest(); // persist the RECONCILED statuses (review r6: the last write predates the
                             // downgrades, leaving scan-estate.v1.json claiming bypassed entries the
                             // fixture actually rejected)
            if (allScanDirs.Count > freshDirs.Count)
            {
                Console.Error.WriteLine($"note: --rescan-only fixture build — {freshDirs.Count} fresh + {allScanDirs.Count - freshDirs.Count} cached = {allScanDirs.Count} repos in the fixture (the estate stays whole)");
                freshDirs = allScanDirs;
            }
        }
        if (File.Exists(ownershipPath))
        {
            OwnershipFile existing;
            try { existing = JsonSerializer.Deserialize<OwnershipFile>(File.ReadAllText(ownershipPath), JsonOpts) ?? throw new JsonException(); }
            catch (JsonException ex) { Console.Error.WriteLine($"error: malformed ownership file {ownershipPath}: {ex.Message}"); return 1; }
            if (existing.SchemaVersion != "ownership.v0")
            { Console.Error.WriteLine($"error: unsupported schemaVersion '{existing.SchemaVersion}' (expected ownership.v0)"); return 1; }
            if (selfTeam is not null && selfTeam != existing.SelfTeamId)
            { Console.Error.WriteLine($"error: --self {selfTeam} differs from the existing ownership selfTeamId {existing.SelfTeamId}"); return 1; }
            // update refuses --self by design; scan-estate did the comparison itself (SPEC-017 §4.3)
            var rcU = Ownership.Update(freshDirs.ToArray(), null, ownershipPath, "new-self", null, "", ownershipPath);
            if (rcU != 0) return rcU;
        }
        else
        {
            if (selfTeam is null)
            { Console.Error.WriteLine("error: --self <teamId> is required to bootstrap ownership.v0.json (teams are never invented)"); return 1; }
            var rcI = Ownership.Init(freshDirs.ToArray(), null, selfTeam, "all-self", null, ownershipPath);
            if (rcI != 0) return rcI;
        }

        // ---- chain: ingest (explicit dirs, all sidecars explicit) → plan → report (§4.4) ----
        // Ingest consumes the SNAPSHOT of the scope bytes this run actually filtered with (read
        // once at the top): a file replaced mid-run cannot split the run's evidence between two
        // scope versions (PR #2 Baz round 2). The snapshot stays in the out dir as provenance.
        var scopePathForIngest = scopePath;
        if (scopePath is not null && scopeText is not null)
        {
            scopePathForIngest = Path.Combine(Path.GetFullPath(outDir), "scope.snapshot.json");
            File.WriteAllText(scopePathForIngest, scopeText.EndsWith("\n") ? scopeText : scopeText + "\n"); // trailing newline: house style, and the fixture copy must equal the snapshot byte-for-byte
        }
        var fixtureDir = Path.Combine(Path.GetFullPath(outDir), "fixture");
        // ---- archived annotation (live 2026-10-22: the synthetic estate's archived repo was scheduled
        // with an executable pin edit — impossible work; archived repos keep evidence, lose waves) ----
        string? archivedPathForIngest = null;
        if (archivedPath is not null)
        {
            if (!File.Exists(archivedPath)) { Console.Error.WriteLine($"error: --archived file not found: {archivedPath}"); return 1; }
            // tolerant carrier (the Ingest.Run precedent): a JSON archived.v0 sidecar is validated and
            // used verbatim; a plain one-name-per-line list is the runbook shape and wraps below (review)
            var archivedRaw = File.ReadAllText(archivedPath).TrimStart('\uFEFF');
            List<string> names;
            if (archivedRaw.TrimStart().StartsWith('{'))
            {
                ArchivedFile? parsedArchive;
                try { parsedArchive = JsonSerializer.Deserialize<ArchivedFile>(archivedRaw, JsonOpts); }
                catch (JsonException) { Console.Error.WriteLine("error: --archived JSON is malformed (expect archived.v0: schemaVersion + repos[])"); return 1; }
                if (parsedArchive?.SchemaVersion != "archived.v0" || parsedArchive.Repos is null)
                { Console.Error.WriteLine("error: --archived JSON must be archived.v0 with a repos array"); return 1; }
                names = parsedArchive.Repos;
            }
            else
                names = File.ReadAllLines(archivedPath).Select(l => l.Trim().TrimStart('\uFEFF')).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
            if (names.Count == 0) { Console.Error.WriteLine("error: --archived file names nothing (JSON repos[] or one repo folder name per line, # comments allowed)"); return 1; }
            // translate each accepted CHECKOUT NAME to its INGESTED repo key (review r3: the fixture
            // identity comes from the scan manifest's remoteUrl, not the folder name — a checkout
            // named service-local ingests as org/service, and the sidecar must say org/service or
            // the annotation silently matches nothing and the repo keeps its wave work)
            var scanDirsByName = freshDirs.Concat(plannedScans.Where(u => Directory.Exists(Path.Combine(scansDir, u.Entry.Name))).Select(u => Path.Combine(scansDir, u.Entry.Name))).Distinct(StringComparer.Ordinal).ToList();
            var nameToKey = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var sd in scanDirsByName)
            {
                var folder = Path.GetFileName(sd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var keys = Ingest.EnumerateRepoKeys(new[] { sd });
                if (keys.Count > 0 && !nameToKey.ContainsKey(folder)) nameToKey[folder] = keys[0];
            }
            // validation accepts BOTH checkout names AND ingested keys (review r4: a sidecar this
            // tool generated contains org/service keys; validating only against folder names rejected
            // the tool's own output — the sidecar format must round-trip)
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e2 in entries) known.Add(e2.Name);
            foreach (var k2 in nameToKey.Values) known.Add(k2);
            var unknown = names.Where(n => !known.Contains(n)).ToList();
            if (unknown.Count > 0) { Console.Error.WriteLine($"error: --archived names {unknown.Count} repo(s) not in this run (checkout names or ingested keys): {string.Join(", ", unknown.Take(3))}{(unknown.Count > 3 ? $" (+{unknown.Count - 3} more)" : "")}"); return 1; }
            var archivedKeysForSidecar = names.Select(n => nameToKey.TryGetValue(n, out var k) ? k : n).Distinct(StringComparer.Ordinal).ToList();
            var translated = archivedKeysForSidecar.Count != names.Count;
            var sidecar = Path.Combine(Path.GetFullPath(outDir), "archived.v0.json");
            Program.WriteArtifactFile(sidecar, JsonSerializer.Serialize(new ArchivedFile { Repos = archivedKeysForSidecar }, WriteOpts).ReplaceLineEndings("\n") + "\n");
            Console.Error.WriteLine($"note: archived annotation recorded ({archivedKeysForSidecar.Count} repo(s){(translated ? ", checkout names translated to their ingested identities" : "")}) — they keep their evidence but are excluded from plan waves (cannot take PRs)");
            archivedPathForIngest = sidecar;
        }

        var rcIngest = Ingest.Run(freshDirs.ToArray(), fixtureDir, producerPath, ownershipPath, hasDelta ? deltaPath : null, null, scopePathForIngest, archivedPathForIngest);
        if (rcIngest != 0) return rcIngest;
        if (!hasDelta)
        {
            // a delta-less rerun must not present the PREVIOUS run's plan/report as current (review)
            foreach (var stale in new[] { "plan.json", "report.md" })
            {
                var sp = Path.Combine(Path.GetFullPath(outDir), stale);
                if (File.Exists(sp)) File.Delete(sp);
            }
            Console.Error.WriteLine("note: plan/report skipped and stale copies removed — no delta in this run (hand-write input/delta.json, bootstrap with --delta-package/--delta-old/--delta-new, or generate candidates from feed truth with drift --emit-deltas <dir>)");
        }
        else
        {
            var plan = Program.LoadEngine(fixtureDir).BuildPlan();
            Program.WriteArtifactFile(Path.Combine(Path.GetFullPath(outDir), "plan.json"), Canonical.Write(plan));
            Program.WriteArtifactFile(Path.Combine(Path.GetFullPath(outDir), "report.md"), Report.Render(plan));
        }

        var nScan = entries.Count(e => e.Status == "scanned");
        var nReuse = entries.Count(e => e.Status == "reused" || e.Status == "rescan-bypassed"); // rescan-bypassed = valid cache riding the fixture — EVIDENCE for the completeness gate (review r3)
        var nSkip = entries.Count(e => e.Status == "skipped" || e.Status == "rescan-bypassed-no-cache"); // a rescan-bypassed repo with no cached scan is MISSING evidence — the INCOMPLETE warning must see it (review r2)
        var nOos2 = entries.Count(e => e.Status == "out-of-scope");
        var nIgn2 = entries.Count(e => e.Status == "ignored");
        var tail = hasDelta ? Path.Combine(Path.GetFullPath(outDir), "report.md") : fixtureDir;
        Console.Error.WriteLine($"estate: {nScan} scanned, {nReuse} reused, {nSkip} skipped, {nOos2} out-of-scope, {nIgn2} ignored → {tail}");
        if (nSkip > 0)
        {
            // a skip tally, not a bare list: 89 scattered one-liners hide the shape that "37/126 scanned" makes obvious
            // (live 2026-10-21: an active estate fetched fresh tips, in-place mode skipped every behind-tip/dirty checkout).
            // The tally is followed by ONE line per skipped repo carrying the FULL reason — the stderr tail rides it
            // (redacted + bounded by TrimReason). Live 2026-11-08: the estate summary tallied "1x tracemap exited 1"
            // while the dying words lived only in the manifest — a summary that drops the receipt sends the operator digging.
            var skipped = entries.Where(e => e.Status == "skipped")
                .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
            var reasons = skipped.GroupBy(e => (e.Reason ?? "unknown").Split('(')[0].Trim())
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal);
            Console.Error.WriteLine("skip reasons: " + string.Join("; ", reasons.Select(g => $"{g.Count()}x {g.Key}")));
            foreach (var s in skipped.Take(15))
                Console.Error.WriteLine($"  skipped {s.Name} — {s.Reason ?? "no reason recorded"}");
            if (skipped.Count > 15)
                Console.Error.WriteLine($"  …and {skipped.Count - 15} more skipped — full receipts in {Path.Combine(Path.GetFullPath(outDir), "scan-estate.v1.json")}");
            else
                Console.Error.WriteLine($"note: full receipts in {Path.Combine(Path.GetFullPath(outDir), "scan-estate.v1.json")}");
        }
        if (nScan + nReuse < nSkip + nOos2 + nIgn2) // most of the estate did NOT make it in — an incomplete fixture must never read as success
            Console.Error.WriteLine($"warning: only {nScan + nReuse}/{entries.Count} repos have fresh evidence — the fixture is INCOMPLETE; fix the skip reasons above (behind-tip or dirty checkouts rescan cleanly under --worktree)");

        var absentReconciledCount = 0; // feeds the footer's attention line (the reconciliation fills it)
        // ---- coverage reconciliation: assigned-but-absent repos, WITH their causes (2026-11-08) ----
        // Ownership.Update's "assigned but absent" warning fires mid-run with no cause attached;
        // the manifest knows WHY each repo is missing. A skipped repo is recoverable (re-run);
        // a repo with no manifest entry at all is stale (moved/renamed/retired). The operator must
        // never join the two lists by hand (live 2026-11-08: one tracemap-exit-1 skip surfaced in
        // BOTH lists with no linkage). Join identity: ownership keys are NormBasic(remoteUrl) forms
        // (host/org/name) whose last segment is the repo folder name the manifest entry carries;
        // mirror aliases keep the repo segment. Best-effort diagnostic — never evidence, never fails a run.
        try
        {
            var own = File.Exists(ownershipPath)
                ? JsonSerializer.Deserialize<OwnershipFile>(File.ReadAllText(ownershipPath), JsonOpts)
                : null;
            if (own is not null && own.Ownerships.Count > 0)
            {
                var absent = new List<string>();
                foreach (var o in own.Ownerships)
                {
                    var key = Ingest.NormalizeRepoBasic(o.Repo);
                    var entry = entries.FirstOrDefault(e =>
                        key == e.Name || key.EndsWith("/" + e.Name, StringComparison.Ordinal));
                    if (entry is null)
                    {
                        absent.Add($"absent {o.Repo}: NOT discovered this run — no scan-set entry (repo moved/renamed/retired, or outside the repos root) — assignment kept; prune by hand if dead (the tool never removes assignments)");
                        continue;
                    }
                    if (entry.Status is "scanned" or "reused" or "rescan-bypassed") continue; // evidenced this run — nothing to reconcile
                    absent.Add(entry.Status switch
                    {
                        "skipped" => $"absent {entry.Name}: SKIPPED this run — {entry.Reason ?? "no reason recorded"} — re-run to recover (assignment kept)",
                        "out-of-scope" => $"absent {entry.Name}: out-of-scope this run — named+counted, never scanned (assignment kept)",
                        "ignored" => $"absent {entry.Name}: ignored this run (assignment kept)",
                        "rescan-bypassed-no-cache" => $"absent {entry.Name}: rescan-only bypass with NO cached scan — re-run without --rescan-only to recover (assignment kept)",
                        _ => $"absent {entry.Name}: status '{entry.Status}' this run (assignment kept)",
                    });
                }
                foreach (var line in absent.OrderBy(l => l, StringComparer.Ordinal)) Console.Error.WriteLine(line);
                absentReconciledCount = absent.Count;
                if (absent.Count > 0)
                    Console.Error.WriteLine($"note: {absent.Count} ownership-assigned repo(s) had no evidence this run — each 'absent' line names its cause");
            }
        }
        catch { /* ownership is optional; a failed reconciliation must never fail the run */ }
        // the footer: elapsed + the consolidated attention line — the LAST thing the operator reads
        // (live 2026-11-10, Joe: "things that are bad" gathered in one place; details live above)
        var attention = new List<string>();
        if (nSkip > 0) attention.Add($"{nSkip} skipped");
        if (absentReconciledCount > 0) attention.Add($"{absentReconciledCount} assigned-but-absent");
        if (nScan + nReuse < nSkip + nOos2 + nIgn2) attention.Add("fixture INCOMPLETE");
        Console.Error.WriteLine(runClock.Elapsed.TotalSeconds < 1
            ? $"estate: scan finished in {runClock.ElapsedMilliseconds}ms — " + (attention.Count > 0 ? $"{attention.Count} thing(s) need attention: {string.Join("; ", attention)} (details above)" : "nothing needs attention")
            : $"estate: scan finished in {runClock.Elapsed.TotalSeconds:0.#}s — " + (attention.Count > 0 ? $"{attention.Count} thing(s) need attention: {string.Join("; ", attention)} (details above)" : "nothing needs attention"));
        if (ciHintsSnapshot is not null) { try { File.Delete(ciHintsSnapshot); } catch { /* best-effort */ } }
        return 0;
    }

    static bool UsableRemoteUrl(string repoPath)
    {
        if (GitT(repoPath, "config --get remote.origin.url", out var u, out _) == 0) return NormalizeOriginUrl(u).Length > 0;
        var rs = RemotesOf(repoPath); // the no-origin single-remote fallback is eligible too (warned at fetch)
        return rs.Length == 1 && GitT(repoPath, $"config --get remote.{rs[0]}.url", out u, out _) == 0 && NormalizeOriginUrl(u).Length > 0;
    }

    static string[] RemotesOf(string repoPath)
    {
        if (GitT(repoPath, "remote", out var list, out _) != 0) return Array.Empty<string>();
        return list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // Transport-folding identity: git@host:org/repo.git, ssh://git@host/org/repo.git and
    // https://host/org/repo.git are ONE repository (live case 2026-10-21: SSH blocked at work,
    // operator carries an https twin remote just to function — origin's transport can be dead
    // while the repository is reachable). Fallback NEVER crosses identities: a different
    // host/path is a different repo, and guessing repos is not ours to do.
    internal static (string Host, string Path) RemoteIdentityOf(string url)
    {
        var t = url.Trim();
        string host, path;
        if (t.StartsWith("http://") || t.StartsWith("https://") || t.StartsWith("ssh://") || t.StartsWith("git://"))
        {
            var noScheme = t[(t.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var slash = noScheme.IndexOf('/');
            if (slash < 0) return ("", "");
            host = noScheme[..slash]; path = noScheme[(slash + 1)..];
        }
        else if (t.Contains('@') && t.Contains(':')) // scp shorthand: git@host:org/repo.git
        {
            var at = t.IndexOf('@');
            var colon = t.IndexOf(':', at);
            if (colon < 0) return ("", "");
            host = t[(at + 1)..colon]; path = t[(colon + 1)..];
        }
        else return ("", "");
        // strip user info (ssh://git@host/... → host): user info is transport detail, not identity —
        // "git@host" vs "host" must fold to the same repository or the fallback never tries (review)
        var atHost = host.LastIndexOf('@');
        if (atHost >= 0) host = host[(atHost + 1)..];
        host = host.TrimEnd('/');
        path = path.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
        return (host.ToLowerInvariant(), path); // hosts case-insensitive; paths stay case-exact (GitHub hosts distinct repos at case-variant paths)
    }

    internal static bool SameRepository(string urlA, string urlB)
    {
        var a = RemoteIdentityOf(urlA); var b = RemoteIdentityOf(urlB);
        return a.Host.Length > 0 && a.Host == b.Host && string.Equals(a.Path, b.Path, StringComparison.Ordinal);
    }

    // Windows checkout reality (first real Windows run, 2026-10-19): `git remote add` stores a
    // local origin URL verbatim (backslash separators) while `git clone` canonicalizes its local
    // URLs to forward slashes — the SAME origin read as two identity keys and the alternate-checkout
    // dedupe silently scanned both. Fold separators ONLY for Windows-shaped local paths (drive
    // letter or UNC): a backslash is a legal filename character on POSIX, where /a\b.git and
    // /a/b.git are distinct origins. Case stays exact (see seenOrigins).
    static string NormalizeOriginUrl(string url)
    {
        var t = url.Trim();
        if ((t.Length >= 2 && t[1] == ':' && char.IsAsciiLetter(t[0])) || t.StartsWith(@"\\"))
            t = t.Replace('\\', '/');
        return Ingest.NormalizeRepoBasic(t);
    }

    // (retired 2026-10-21: eligibility now resolves an effective remote — origin, or the single
    //  remote with a warning; multi-remote-without-origin still refuses — see the eligibility loop)

    static bool CacheKeyMatches(CacheMeta meta, string? versionsKey, string? dllHash)
    {
        // Same key KIND wins: both versions-keyed -> compare sets; both legacy/dll -> compare hashes.
        // A null on either side (pre-versions tracemap, stub scanner) falls back to the dll hash —
        // mismatching kinds rescan once, then the stronger key holds.
        if (meta.TracemapVersionsSha256 is { } mKey && versionsKey is { } rKey && !mKey.StartsWith("dll:") && !rKey.StartsWith("dll:"))
            return mKey == rKey;
        return meta.TracemapSha256 == dllHash;
    }

    static string Sha7(string sha) => sha.Length <= 7 ? sha : sha[..7];
    static string Ord(string? s) => s ?? "";

    // An existing bin tree can survive a rollback or contain unrelated project outputs.
    static string InPlaceFreshness(string? fingerprint) => fingerprint is null ? "none" : "stale";

    // Bounded manual walk (Codex P2 r3): Take() bounds matches, NOT the traversal — the walk itself
    // carries the budget. Truncation FAILS CLOSED everywhere it flows (freshness => stale; fingerprint
    // => "!truncated" sentinel that never equals a real hash).
    const int MaxDepsManifests = 2048;
    const int MaxWalkedDirs = 50_000;
    const int MaxWalkedEntries = 500_000; // C13 r4: a single wide directory must not defeat the budget either
    static (List<string> Files, bool Truncated) DepsManifests(string root)
    {
        if (!Directory.Exists(root)) return (new List<string>(), false);
        var found = new List<string>();
        var truncated = false;
        var stack = new Stack<(string Dir, bool InBin)>();
        stack.Push((root, false));
        var walked = 0;
        long entriesSeen = 0;
        while (stack.Count > 0)
        {
            if (++walked > MaxWalkedDirs) { truncated = true; break; }
            var (dir, inBin) = stack.Pop();
            System.Collections.Generic.IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception) when (ex581(dir)) { truncated = true; continue; } // unreadable subtree = incomplete evidence — FAIL CLOSED (C11 r4)
            var broke = false;
            foreach (var e in SafeIterate(entries, () => truncated = true)) // C16 r5: lazy enumeration throws from MoveNext, not creation
            {
                if (++entriesSeen > MaxWalkedEntries) { truncated = true; broke = true; break; }
                string name;
                FileAttributes attrs;
                try { name = Path.GetFileName(e); attrs = File.GetAttributes(e); }
                catch (Exception) when (ex581(e)) { truncated = true; continue; }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue; // links never followed (Baz r4) — an outside-the-repo deps.json is not this repo's evidence
                    if (name is ".git" or "node_modules" or ".vs" or "packages") continue; // never productive
                    stack.Push((e, inBin || name.Equals("bin", StringComparison.OrdinalIgnoreCase)));
                }
                else if (inBin && name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(e);
                    if (found.Count > MaxDepsManifests) { truncated = true; broke = true; break; }
                }
            }
            if (broke || truncated) break;
        }
        if (truncated) { /* single warning site below */ }
        if (truncated)
            Console.Error.WriteLine($"warning: deps.json discovery under {root} exceeded its budget ({MaxDepsManifests} manifests / {MaxWalkedDirs} dirs) — evidence treated conservatively (stale; fingerprint sentinel)");
        return (found.OrderBy(f => f, StringComparer.Ordinal).ToList(), truncated);
        static bool ex581(string d) => true; // unreadable path: skip, never abort the estate
        static IEnumerable<string> SafeIterate(IEnumerable<string> source, Action markTruncated)
        {
            IEnumerator<string>? it = null;
            try
            {
                try { it = source.GetEnumerator(); }
                catch (Exception) { markTruncated(); yield break; } // acquisition failure = incomplete evidence, fail closed
                while (true)
                {
                    string current;
                    try { if (!it.MoveNext()) yield break; current = it.Current; }
                    catch (Exception) { markTruncated(); yield break; } // MoveNext failure (mid-iteration removal etc.)
                    yield return current;
                }
            }
            finally { it?.Dispose(); } // Baz r6: manually owned enumerators are disposed on EVERY exit
        }
    }

    internal static bool HasContentFingerprint(string? value)
    {
        const string prefix = "content-v1:";
        return value is not null && value.StartsWith(prefix, StringComparison.Ordinal) &&
            value.Length == prefix.Length + 64 && value[prefix.Length..].All(Uri.IsHexDigit);
    }

    // Bound content reads to the scanner's per-file and aggregate budgets. Never
    // let two partial observations compare equal, even if their metadata matches.
    static string? DepsFingerprint(string root)
    {
        var (files, truncated) = DepsManifests(root);
        if (truncated) return "!truncated";
        if (files.Count == 0) return null;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var remaining = 64 * 1024 * 1024;
        var buffer = new byte[65536];
        try
        {
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if (info.Length > Math.Min(remaining, 8 * 1024 * 1024) || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "!truncated";
                var size = (int)info.Length;
                remaining -= size;
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Path.GetRelativePath(root, file)}\0{size}\0{info.LastWriteTimeUtc.Ticks}\0")));
                using var stream = File.OpenRead(file);
                while (size > 0)
                {
                    var n = stream.Read(buffer, 0, Math.Min(size, buffer.Length));
                    if (n == 0) return "!truncated";
                    hash.AppendData(buffer, 0, n);
                    size -= n;
                }
                if (stream.ReadByte() != -1) return "!truncated";
            }
            return "content-v1:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "!truncated"; }
    }

    // crash-leftover sweep: exact-pattern children for THIS repo under <root>/ua/ only — never beyond the namespace (§3.2)
    // satellite leaves: hex-only since 2026-10-21 (path budget), but the sweep still recognizes the
    // older <name>-<hex8> shape so leftovers from earlier runs are cleaned too. Ownership is ALWAYS
    // verified against `git worktree list` — the pattern is a filter, never the authority.
    static bool IsSatelliteLeaf(string leaf, string name) =>
        (leaf.Length == 8 && leaf.All(Uri.IsHexDigit))
        || (leaf.StartsWith(name + "-", StringComparison.Ordinal)
            && leaf.Length == name.Length + 1 + 8
            && leaf[(name.Length + 1)..].All(Uri.IsHexDigit));

    static void SweepWorktreeLeftovers(string repoPath, string uaRoot, string name)
    {
        if (!Directory.Exists(uaRoot)) return;
        // OWNERSHIP-CHECKED sweep (Baz r2): a pattern-matching directory is ours only if git itself
        // lists it as this repo's worktree — a foreign actor creating <name>-<8hex> inside ua/ survives.
        GitT(repoPath, "worktree list --porcelain", out var wl, out _);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in wl.Split('\n'))
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                owned.Add(Path.GetFullPath(line["worktree ".Length..].Trim()));
        var swept = 0;
        var sweepBound = MaxWalkedDirs * 4;
        try
        {
        foreach (var d in Directory.EnumerateDirectories(uaRoot).Take(sweepBound + 1)) // +1 lookahead: the boundary entry IS processed; the warning fires only on overflow (Baz r9)
        {
            if (++swept > sweepBound) { Console.Error.WriteLine($"warning: worktree cleanup under {uaRoot} hit its enumeration bound — sweep incomplete this run"); break; }
            if (!(owned.Contains(Path.GetFullPath(d))
                && (IsSatelliteLeaf(Path.GetFileName(d), name)))) continue;
            GitT(repoPath, "worktree remove --force \"" + d + "\"", out _, out _);
            GitT(repoPath, "worktree prune", out _, out _);
            if (Directory.Exists(d)) TryDeleteDir(d); // dir survived an admin-less removal
        }
        }
        catch (Exception) { Console.Error.WriteLine($"warning: worktree cleanup under {uaRoot} could not enumerate — leftover satellites may remain; remove manually"); } // C29 r9
    }

    // Reason strings reach BOTH the console and scan-estate.v1.json — a file artifact --sanitized
    // never transforms by design — so credential-bearing URL userinfo is scrubbed HERE, at the
    // source, unconditionally (PR #2 Baz round 1 + Codex P1 round 2: git fetch stderr happily
    // echoes the remote URL, and PATs ride as USERNAME-ONLY userinfo — https://PAT@host — no colon).
    internal static string TrimReason(string text)
    {
        var lines = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        // git prints PROGRESS first and the failure LAST ("Preparing worktree..." then "fatal: ..." —
        // live 2026-10-21: a skip reason read "worktree add failed: Preparing worktree", useless).
        // Prefer the fatal/error line; fall back to the first line for non-git errors.
        var chosen = lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal))
            ?? lines.FirstOrDefault() ?? "";
        var scrubbed = System.Text.RegularExpressions.Regex.Replace(chosen,
            @"([a-zA-Z][a-zA-Z0-9+.\-]*://)[^\s/@]+@", "$1***@"); // scheme://ANY-userinfo@ (token or user:pass)
        scrubbed = System.Text.RegularExpressions.Regex.Replace(scrubbed,
            @"\b[^\s/@]+@(?=[a-zA-Z0-9._\-]+[.:])", "***@"); // scheme-less userinfo@host — dotted OR scp-style `host:`; `_` included (Redact.cs accepts it in hosts — PR #2 Codex r4)
        // A masked SINGLE-LABEL host (`***@ghe:`) would still name the internal alias, and it rides
        // both the manifest and sanitized stderr (Redact.UrlRe doesn't parse the masked form — PR #2
        // Baz r4); single-label hosts are exactly what the redactor treats as sensitive, so mask them
        // too — in scp form (terminated by :) AND scheme form (terminated by / ? # or end — PR #2
        // Codex r5). Dotted hosts keep their diagnostic value (the credential was the userinfo).
        scrubbed = System.Text.RegularExpressions.Regex.Replace(scrubbed,
            @"(\*\*\*@)(?![a-zA-Z0-9_\-]*\.)([a-zA-Z0-9_\-]+)(?=[:/?#]|$)", "$1***");
        return scrubbed.Length <= 200 ? scrubbed : scrubbed[..200];
        return scrubbed.Length <= 200 ? scrubbed : scrubbed[..200];
    }

    static string? CachedCommitSha(string manifestPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            return doc.RootElement.TryGetProperty("commitSha", out var sha) ? sha.GetString() : null;
        }
        catch { return null; }
    }

    // stale .tmp/.old swap siblings for one repo — an interrupted run must not strand discoverable garbage
    // dot-prefixed swap siblings (.name.tmp-<8hex> / .name.old-<8hex>) — the exact forms
    // ClearLeftovers removes for scanned repos; rescan-only's fixture collection must never
    // read them as scan dirs (review: interrupted passes leave both files present)
    static bool IsSwapDir(string folderName)
    {
        if (!folderName.StartsWith('.')) return false;
        return folderName.Contains(".tmp-") || folderName.Contains(".old-");
    }

    static void ClearLeftovers(string scansDir, string name)
    {
        // EXACT forms .{name}.tmp-<8hex> / .{name}.old-<8hex> — the marker sits immediately after the
        // name; a sibling repo foo.tmp-bar's active .foo.tmp-bar.tmp-<hex> can NEVER match (C32 r10)
        foreach (var d in Directory.EnumerateDirectories(scansDir))
        {
            var fn = Path.GetFileName(d);
            foreach (var marker in new[] { ".tmp-", ".old-" })
            {
                var prefix = "." + name + marker;
                if (fn.StartsWith(prefix, StringComparison.Ordinal)
                    && fn.Length == prefix.Length + 8
                    && fn[(prefix.Length)..].All(Uri.IsHexDigit)) { TryDeleteDir(d); break; }
            }
        }
    }

    static void TryDeleteDir(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* racing cleanup */ }
            Directory.Delete(dir, true);
        }
        catch (Exception ex) { Console.Error.WriteLine($"warning: could not clean {dir} ({ex.Message}) — remove it manually"); }
    }

    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true, Encoder = StableJsonEncoder.Instance }; // Encoder pins WRITE bytes (cache metadata); reads are unaffected
    static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = StableJsonEncoder.Instance };
}
