using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpgradeAuthority;

// SPEC-005: converts REAL tracemap scan output to planner fixture format.
// Input model verified against actual tracemap scan output (not source-code reading):
//   - CPM/Directory.Packages.props constraints arrive as csproj facts with version: ""
//   - dependencyNames is a comma-joined string, not an array
//   - buildStatus/analysisLevel/knownGaps/AnalysisGap facts determine coverage honesty
//   - lockfile rows are per-(lockfile, TFM, package) — versions can differ across TFMs
//   - one repo per scan output directory
public static class Ingest
{
    sealed class TmFact
    {
        [JsonPropertyName("factId")] public string? FactId { get; set; }
        [JsonPropertyName("scanId")] public string? ScanId { get; set; }
        [JsonPropertyName("repo")] public string? Repo { get; set; }
        [JsonPropertyName("commitSha")] public string? CommitSha { get; set; }
        [JsonPropertyName("factType")] public string? FactType { get; set; }
        [JsonPropertyName("ruleId")] public string? RuleIdProp { get; set; }
        [JsonPropertyName("evidenceTier")] public string? EvidenceTier { get; set; }
        [JsonPropertyName("evidence")] public TmEvidence? Evidence { get; set; }
        [JsonPropertyName("properties")] public Dictionary<string, JsonElement>? Properties { get; set; }
        // dependency-graph v0 §13: the fact's own project path (FactFactory's projectPath argument).
        // JsonElement, not string: a fact carrying a non-string value must read as ABSENT here, exactly
        // as it did before this field existed — a new reader may not turn an ignored oddity into a crash.
        [JsonPropertyName("projectPath")] public JsonElement? ProjectPath { get; set; }
    }

    sealed class TmEvidence
    {
        [JsonPropertyName("filePath")] public string? FilePath { get; set; }
        [JsonPropertyName("startLine")] public int? StartLine { get; set; }
        [JsonPropertyName("endLine")] public int? EndLine { get; set; }
        [JsonPropertyName("extractorVersion")] public JsonElement? ExtractorVersion { get; set; } // which scanner version read the fact (e.g. project-file/0.4.2) — JsonElement for the same reason as TmFact.ProjectPath
    }

    sealed class TmManifest
    {
        [JsonPropertyName("repoName")] public string? RepoName { get; set; }
        [JsonPropertyName("remoteUrl")] public string? RemoteUrl { get; set; }
        [JsonPropertyName("commitSha")] public string? CommitSha { get; set; }
        [JsonPropertyName("buildStatus")] public string? BuildStatus { get; set; }
        [JsonPropertyName("analysisLevel")] public string? AnalysisLevel { get; set; }
        [JsonPropertyName("scanProfile")] public string? ScanProfile { get; set; }
        [JsonPropertyName("knownGaps")] public List<string>? KnownGaps { get; set; }
    }

    // ---- the scanner's corrected contract (TraceMap #1026): the ONE integration point ----
    // Only a qualified Include establishes membership by itself. Earlier scanners
    // collapsed Include and Update; future versions require explicit qualification.
    internal static Func<string?, IReadOnlyDictionary<string, JsonElement>?, string?> ExplicitDeclaration { get; set; } = Eligibility.StatedDeclaration; // (extractorVersion, properties)

    internal static string NormalizeRepoBasic(string repo) => NormBasic(repo); // SPEC-014: shared normalization
    static string NormBasic(string repo)
    {
        var r = repo.Trim();
        if (r.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) r = r[7..];
        if (r.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) r = r[8..];
        r = r.TrimEnd('/');
        if (r.EndsWith(".git")) r = r[..^4];
        return r.TrimEnd('/');
    }

    static string? ExtractorOf(TmFact f) => f.Evidence?.ExtractorVersion is { ValueKind: JsonValueKind.String } ev ? ev.GetString() : null; // which scanner version read the row (a non-string reads as absent)

    // ---- which rows ua reads (docs/contracts/ua-dependency-graph-v0.md §25) ----
    // Decided once, here, before any index is built from a row. A package row is NuGet's when it says so;
    // when it names no ecosystem it is NuGet's only by naming a NuGet manifest. A row that names another
    // ecosystem — or none and no NuGet manifest — is counted and not read: it qualifies no NuGet row,
    // reaches no lock rows and no pin, and owns no lock file.
    static readonly HashSet<string> NuGetManifestKinds = new(StringComparer.OrdinalIgnoreCase) { "csproj", "vbproj", "fsproj", "packages.config", "packages.lock.json", "deps.json", "Directory.Packages.props" };
    static bool ReadsAsNuGet(TmFact f)
    {
        var ecosystem = Prop(f, "ecosystem", "packageManager");
        if (!string.IsNullOrWhiteSpace(ecosystem)) return string.Equals(ecosystem.Trim(), "nuget", StringComparison.OrdinalIgnoreCase);
        var kind = Prop(f, "manifestKind");
        return kind is not null && NuGetManifestKinds.Contains(kind);
    }
    // a structural row — a project, a target, a solution — names no manifest: it is read unless it names another ecosystem
    static bool StructureIsNuGet(TmFact f) => Prop(f, "ecosystem", "packageManager") is not { } stated || string.Equals(stated.Trim(), "nuget", StringComparison.OrdinalIgnoreCase);
    // only a NuGet project file can own a lock file
    static bool IsNuGetProject(string path) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    static string? Prop(TmFact f, params string[] keys)
    {
        if (f.Properties is null) return null;
        foreach (var k in keys)
            if (f.Properties.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String)
            { var s = v.GetString(); if (!string.IsNullOrEmpty(s)) return s; }
        return null;
    }

    static string RepoKey(TmFact f, TmManifest? manifest) // SPEC-014 identity stays private; EnumerateRepoKeys is the shared surface
    {
        // Identity: remoteUrl when present (full path, org-repo disambiguated); fallback repoName
        var url = manifest?.RemoteUrl;
        if (!string.IsNullOrEmpty(url)) return NormBasic(url);
        return f.Repo ?? manifest?.RepoName ?? "unknown";
    }

    public static int Run(string[] scanDirs, string outDir, string? producerPath, string? ownershipPath, string? deltaPath, string? scansRoot = null, string? scopePath = null, string? archivedPath = null)
    {
        var ingestGaps = new List<string>(); // stderr warnings (flat)
        var repoIngestGaps = new List<(string Key, string Value)>(); // per-repo coverage gaps
        var estateIngestGaps = new List<string>(); // estate-wide (missing sidecars, etc.)
        var repoIngestNotes = new List<(string Key, string Value)>(); // per-repo coverage NOTES (SPEC-015: informational, never affect status)
        // SPEC-017 §3: --scope — validated by the one shared validator; explicit dirs are deliberate
        // acts and are never filtered (warned instead), discovery children are skipped but still
        // register their repo name for alternate-snapshot detection (excluding svc must not let
        // svc-net48 sneak in as the "first" snapshot).
        var (scope, scopeRc) = Scope.LoadForCli(scopePath);
        if (scopeRc != 0) return scopeRc;
        string? canonicalScopeText = null; // the CANONICAL bytes (a plain list normalized here) — persisted below so plan/registry/drift/audit can load what ingest accepted (review: verbatim plain list broke every loader)
        if (scopePath is not null)
        {
            var (canonical, _) = Scope.ReadCanonicalText(scopePath); // validated by LoadForCli above
            canonicalScopeText = canonical;
        }
        if (scope is not null)
            foreach (var d in scanDirs)
                if (!Scope.IsInScope(Path.GetFileName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), scope))
                    Console.Error.WriteLine($"warning: {Path.GetFileName(d)} is out of scope by config — included because explicit");
        // SPEC-011 --scans-root: depth-1 discovery of child scan dirs (facts.ndjson present), name-ordered;
        // manifest-only children warn and are skipped; union with explicit dirs deduped by resolved path.
        if (scansRoot is not null)
        {
            if (!Directory.Exists(scansRoot))
            { Console.Error.WriteLine($"error: --scans-root directory not found: {scansRoot}"); return 1; }
            var root = Path.GetFullPath(scansRoot);
            var seenRepoNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in scanDirs) { var rn0 = TryReadRepoName(d); if (rn0 is not null) seenRepoNames.Add(rn0); } // explicit dirs count too — an alternate snapshot skips even when its twin was explicit
            // Normalize for dedup via the FILESYSTEM's own casing (volumes differ; the OS is not the truth):
            // resolve each existing path to its on-disk spelling, then compare ordinally. Symlinks stay
            // distinct (documented limitation) — resolution follows spelling, not links.
            var explicitSet = new HashSet<string>(scanDirs.Select(CanonicalDirPath), StringComparer.Ordinal);
            foreach (var child in Directory.GetDirectories(root).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
            {
                if (explicitSet.Contains(CanonicalDirPath(child))) continue;
                var childName = Path.GetFileName(child);
                if (IsSwapDir(childName)) { Console.Error.WriteLine($"note: {childName} ignored (scan-estate swap leftover, not a scan)"); continue; } // SPEC-017: .name.tmp-*/.name.old-* are never discovered; arbitrary dot-named scans stay discoverable (SPEC-011 contract, PR #2 Baz round 1)
                if (scope is not null && !Scope.IsInScope(childName, scope))
                {
                    var rnX = TryReadRepoName(child);
                    if (rnX is not null) seenRepoNames.Add(rnX); // excluded children still register for alternate detection
                    Console.Error.WriteLine($"note: {childName} skipped by discovery (out of scope by config)");
                    continue;
                }
                // An alternate snapshot of an already-discovered repo is not silently combinable —
                // combining two commits of one repo is a deliberate act (explicit dirs), never discovery.
                var rn = TryReadRepoName(child);
                if (rn is not null && seenRepoNames.Contains(rn))
                { Console.Error.WriteLine($"note: {Path.GetFileName(child)} skipped by discovery (alternate snapshot of '{rn}' — pass it explicitly to combine deliberately)"); continue; } // run-level discovery decision — stderr only (routing it into coverage notes would break SPEC-011 byte-equality: the explicit-dirs equivalent run has no such event)
                if (File.Exists(Path.Combine(child, "facts.ndjson")))
                {
                    if (File.Exists(Path.Combine(child, "scope.v0.json")))
                        Console.Error.WriteLine($"note: scope.v0.json found in scan dir {Path.GetFileName(child)} — ignored (pass --scope <file> explicitly; a stray file in a scan dir must not speak for the run)");
                    scanDirs = scanDirs.Append(child).ToArray();
                    var repoName = TryReadRepoName(child);
                    if (repoName is not null) seenRepoNames.Add(repoName);
                    continue;
                }
                if (File.Exists(Path.Combine(child, "scan-manifest.json")))
                    Console.Error.WriteLine($"warning: {Path.GetFileName(child)} looks like a scan (scan-manifest.json) but has no facts.ndjson — skipped");
            }
        }
        if (scanDirs.Length == 0) { Console.Error.WriteLine("error: at least one tracemap scan directory required"); return 1; }

        // SPEC-011 §3: sidecar auto-discovery is single-dir-only. With 2+ scan dirs, run-wide sidecars
        // are estate-level decisions — first-match discovery would let one repo's leftover file speak
        // for the rest. Each missing explicit flag is a typed error naming it.
        var multiDirMissing = new List<string>(); // deferred multi-dir sidecar check (producer may be satisfied by PackageProduced facts)
        var producerSatisfiedByScan = true;
        if (scanDirs.Length > 1)
        {
            if (producerPath is null) producerSatisfiedByScan = false; // re-checked after facts parse (B1(b))
            if (ownershipPath is null) multiDirMissing.Add("--ownership");
            // delta deliberately NOT here: it is optional at fixture-build time (estate-first flow —
            // registry/drift/audit never read it; the campaign commands refuse with instructions)
        }

        // Parse all scans (multi-dir: one per repo)
        var manifests = new List<(string dir, TmManifest? manifest)>();
        var allFacts = new List<(TmFact fact, TmManifest? manifest, string dir)>();
                                
        foreach (var dir in scanDirs)
        {
            var factsPath = Path.Combine(dir, "facts.ndjson");
            if (!File.Exists(factsPath)) { Console.Error.WriteLine($"error: missing {factsPath}"); return 1; }
            var manifestPath = Path.Combine(dir, "scan-manifest.json");
            TmManifest? manifest = null;
            if (File.Exists(manifestPath))
                manifest = JsonSerializer.Deserialize<TmManifest>(File.ReadAllText(manifestPath), JsonOpts);
            manifests.Add((dir, manifest));

            foreach (var line in File.ReadLines(factsPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var f = JsonSerializer.Deserialize<TmFact>(line, JsonOpts);
                if (f is not null) allFacts.Add((f, manifest, dir));
            }
        }

        // Determine identity keys
        var repoKeys = new SortedDictionary<string, (string label, TmManifest? manifest)>(StringComparer.Ordinal);
        foreach (var (f, manifest, dir) in allFacts)
        {
            var key = RepoKey(f, manifest);
            var label = f.Repo ?? manifest?.RepoName ?? key;
            if (!repoKeys.ContainsKey(key)) repoKeys[key] = (label, manifest);
        }
        // Repos from manifests with zero facts
        foreach (var (dir, manifest) in manifests)
        {
            if (manifest?.RepoName is { } rn)
            {
                var key = RepoKey(new TmFact { Repo = rn }, manifest);
                if (!repoKeys.ContainsKey(key)) repoKeys[key] = (rn, manifest);
            }
        }
        // delta is OPTIONAL at fixture-build time (the estate-first flow: "i don't want a delta file,
        // i want everything" — registry/drift/audit never read it; only the campaign commands need one,
        // and they refuse with instructions when it's absent)
        var deltaFile = deltaPath ?? (scanDirs.Length == 1 ? Path.Combine(scanDirs[0], "delta.json") : null); // auto-discovery is single-dir only — a multi-dir run with no --delta proceeds delta-less
        // an EXPLICIT --delta that does not exist is a typo, not an intent: refuse (typed), never
        // silently build without it — downstream plan/report/apply would fail far from the cause (review)
        if (deltaPath is not null && !File.Exists(deltaPath))
        {
            Console.Error.WriteLine($"error: --delta file not found: {deltaPath} — an explicit delta path must exist (omit the flag for a delta-less build)");
            return 3;
        }
        // --archived is validated BEFORE anything is written (review r6): Program.LoadEngine validates
        // input/archived.v0.json, so an unvalidated copy would let one bad operator file atomically replace
        // a usable fixture with one every engine-backed command refuses to load. Same checks as LoadEngine.
        if (archivedPath is not null)
        {
            if (!File.Exists(archivedPath))
            {
                Console.Error.WriteLine($"error: --archived file not found: {archivedPath} — an explicit archived path must exist (omit the flag for no annotation)");
                return 3;
            }
            var archivedText = File.ReadAllText(archivedPath).TrimStart('\uFEFF');
            if (archivedText.TrimStart().StartsWith('{'))
            {
                ArchivedFile? parsed;
                try { parsed = JsonSerializer.Deserialize<ArchivedFile>(archivedText, JsonOpts); }
                catch (JsonException ex)
                {
                    Console.Error.WriteLine($"error: sidecar {Path.GetFileName(archivedPath)}: invalid JSON ({ex.Message}) — expected archived.v0 (schemaVersion + repos[]) or a plain one-name-per-line list");
                    return 5;
                }
                if (parsed?.SchemaVersion != "archived.v0")
                {
                    Console.Error.WriteLine($"error: sidecar {Path.GetFileName(archivedPath)}: schemaVersion mismatch — expected 'archived.v0', got '{parsed?.SchemaVersion ?? "missing"}'");
                    return 5;
                }
                if (parsed.Repos is null)
                {
                    Console.Error.WriteLine($"error: sidecar {Path.GetFileName(archivedPath)}: repos is null — a file with no entries must not exist at all");
                    return 5;
                }
            }
        }
        var hasDelta = deltaFile is not null && File.Exists(deltaFile);
        Console.Error.WriteLine($"ingest: {allFacts.Count} fact(s) across {repoKeys.Count} repo(s) from {scanDirs.Length} scan dir(s){(hasDelta ? "" : " — no delta (see note)")}");
        Console.Error.WriteLine("ingest: classifying gaps vs compile-health, joining lockfile rows, writing the fixture...");
        if (!hasDelta)
            Console.Error.WriteLine($"note: no delta found at {deltaFile} — building the fixture WITHOUT one (registry/drift/audit are unaffected; plan/report/apply/export require input/delta.json — see README 'Where the delta comes from')");

        // ---- consumer facts (PackageReferenced, non-lockfile) ----
        var evidence = new Dictionary<string, List<Fact>>(StringComparer.Ordinal);
        // ---- repo target-framework evidence (TargetFrameworkDeclared) ----
        // collected from the SAME fact stream: tracemap emits one fact per declared framework
        // (TargetFramework/TargetFrameworks split on ';') — the TFM channel for estates without
        // lockfiles or indexed build output (a csproj PackageReference names no framework).
        var repoFrameworks = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        // ---- repo structure (dependency-graph v0 §13B) ----
        // ProjectDeclared gives the project inventory, TargetFrameworkDeclared each project's own
        // frameworks (its projectPath), SolutionDeclared the solution FILES. An inventory only: the
        // scanner evidences no project-to-solution membership, so none is written — the graph reports
        // that membership as unknown rather than letting a solution file imply a build group.
        var structure = new Dictionary<string, (SortedSet<string> Solutions, SortedDictionary<string, SortedSet<string>> Projects)>(StringComparer.Ordinal);
        SortedSet<string> StructureProject(string repoKey, string projectPath)
        {
            if (!structure.TryGetValue(repoKey, out var s)) structure[repoKey] = s = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
            return s.Projects.TryGetValue(projectPath, out var tfms) ? tfms : s.Projects[projectPath] = new(StringComparer.OrdinalIgnoreCase);
        }
        var deferredUnevidenced = new List<(string Repo, string Pkg, string FactId)>(); // resolved after the CPM pin correlation — see the gap-deferral note in the loop
        // rows ua does not read, by repository and by what they are — one diagnostic per repository, never silent
        var notRead = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        void NotRead(string repoKey, TmFact f, string what)
        {
            var ecosystem = Prop(f, "ecosystem", "packageManager") is { } statedEcosystem ? statedEcosystem.Trim().ToLowerInvariant() : "no ecosystem and no NuGet manifest";
            var cell = $"{ecosystem} ({what})";
            if (!notRead.TryGetValue(repoKey, out var byWhat)) notRead[repoKey] = byWhat = new(StringComparer.Ordinal);
            byWhat[cell] = byWhat.GetValueOrDefault(cell) + 1;
        }
        var inventoried = new HashSet<(string Repo, string Project)>(); // every NuGet project a scan declares
        var unversioned = new HashSet<string>(StringComparer.Ordinal);
        var takenAt = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal); // repository → revision → NuGet rows taken there
        void TakenAt(string repoKey, string? commit)
        {
            if (string.IsNullOrWhiteSpace(commit) || commit == "unknown") { unversioned.Add(repoKey); return; }
            if (!takenAt.TryGetValue(repoKey, out var byRevision)) takenAt[repoKey] = byRevision = new(StringComparer.Ordinal);
            byRevision[commit] = byRevision.GetValueOrDefault(commit) + 1;
        }
        // ---- declaration eligibility (TraceMap #1026; Eligibility in Models.cs) ----
        // Legacy project-file scanners collapse <PackageReference Include="X"/> and <PackageReference
        // Update="X"/> into one row that carries no operation, so a row alone cannot establish that the
        // repo consumes the package (an orphan Update modifies nothing). Membership is established only
        // by (1) the scanner's own corrected contract stating an eligible declaration, or (2) something
        // independent of the operation: a resolved DIRECT dependency for the same repo and package
        // (a transitive resolution is not consumption), or a declared reference for the same repo and
        // package — the Update of an item the repo really does reference. Everything else is
        // edit-site metadata: kept on disk, never a consumer, never an edit.
        // the project that OWNS a reference row; the site (evidence.filePath) may be an imported file.
        // A scan that states no owner (every extractor before project-file/0.5.0) leaves the site as its own owner.
        static string OwnerOf(TmFact f) => TextEl(f.ProjectPath) is { Length: > 0 } owner && owner != (f.Evidence?.FilePath ?? "") ? owner : (f.Evidence?.FilePath ?? "unknown-path");
        var explicitIncludes = new HashSet<TmFact>();
        var declaredRefs = new Dictionary<(string Repo, string Project, string Pkg), List<(string Commit, string Tfm)>>(); // a declared reference of the SAME project, at its revision and target
        var resolvedDirect = new Dictionary<(string Repo, string Pkg), List<(string Lockfile, string Tfm, string Commit, bool BesideProject)>>();
        // projects and frameworks FIRST: a declaration row precedes its own ProjectDeclared / TargetFrameworkDeclared facts
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "ProjectDeclared" && f.FactType != "TargetFrameworkDeclared") continue;
            if (!StructureIsNuGet(f)) continue;
            if (f.FactType == "ProjectDeclared")
            {
                var pj = Prop(f, "path") ?? TextEl(f.ProjectPath) ?? f.Evidence?.FilePath;
                if (!string.IsNullOrWhiteSpace(pj)) { StructureProject(RepoKey(f, manifest), pj); inventoried.Add((RepoKey(f, manifest), pj)); }
            }
            else if (f.FactType == "TargetFrameworkDeclared")
            {
                var tfm0 = Prop(f, "targetFramework");
                var fwProject0 = TextEl(f.ProjectPath) ?? f.Evidence?.FilePath;
                if (!string.IsNullOrWhiteSpace(tfm0) && !string.IsNullOrWhiteSpace(fwProject0))
                    foreach (var piece in tfm0.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) StructureProject(RepoKey(f, manifest), fwProject0).Add(piece);
            }
        }
        static string DirOf(string path) => Path.GetDirectoryName(path.Replace('\\', '/').TrimEnd('/')) ?? "";
        // The project a resolution file belongs to: exactly one NuGet project a scan declares where a lock
        // file sits — NuGet writes it beside its project — or, for build output, exactly one at the nearest
        // directory above it. Null when there is none or more than one: a row whose project cannot be named
        // qualifies nothing.
        string? LockProject(string repoKey, string lockfile, bool buildOutput)
        {
            var projects = inventoried.Where(p2 => p2.Repo == repoKey && IsNuGetProject(p2.Project)).Select(p2 => p2.Project).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (projects.Count == 0) return null;
            for (var dir = DirOf(lockfile); ; dir = Path.GetDirectoryName(dir) ?? "")
            {
                var owners = projects.Where(p2 => string.Equals(DirOf(p2), dir, StringComparison.Ordinal)).ToList();
                if (owners.Count > 0) return owners.Count == 1 ? owners[0] : null;
                if (!buildOutput || dir.Length == 0) return null;
            }
        }
        // A resolved DIRECT dependency qualifies a reference row of the SAME project only when four things are
        // known: the revision of each is stated and equal; the lock file's project is that one project; the
        // lock row is for a target that project declares; and — when the reference row names a target — for
        // that target. Anything else leaves the row unqualified, and says which of the conditions failed.
        string[] CorroborationConditions = ["revision unknown or different", "owner not established", "target not applicable"];
        bool Corroborated(string repoKey, string owner, string pkg, string rowCommit, string rowTfm, out string why)
        {
            why = "";
            if (!resolvedDirect.TryGetValue((repoKey, pkg.ToLowerInvariant()), out var locks2)) return false;
            var failed = new List<string>();
            foreach (var (lockfile, tfm, commit, buildOutput) in locks2)
            {
                if (commit.Length == 0 || rowCommit.Length == 0 || !string.Equals(commit, rowCommit, StringComparison.OrdinalIgnoreCase)) { failed.Add(CorroborationConditions[0]); continue; }
                if (LockProject(repoKey, lockfile, buildOutput) is not { } lockProject || !string.Equals(lockProject, owner, StringComparison.Ordinal)) { failed.Add(CorroborationConditions[1]); continue; }
                if (tfm.Length == 0 || !structure.TryGetValue(repoKey, out var s3) || !s3.Projects.TryGetValue(owner, out var tfms) || tfms.Count == 0 || !tfms.Contains(tfm)) { failed.Add(CorroborationConditions[2]); continue; }
                if (rowTfm.Length > 0 && !string.Equals(rowTfm, tfm, StringComparison.OrdinalIgnoreCase)) { failed.Add(CorroborationConditions[2]); continue; }
                return true;
            }
            why = string.Join("; ", CorroborationConditions.Where(failed.Contains));
            return false;
        }
        // A declared reference of the same project qualifies a row the scan could not name the operation of
        // when both were taken at one stated revision, and the declaration is unconditional or for the row's
        // own target.
        bool DeclaredFor(string repoKey, string owner, string pkg, string rowCommit, string rowTfm)
            => rowCommit.Length > 0 && declaredRefs.TryGetValue((repoKey, owner, pkg.ToLowerInvariant()), out var declared)
               && declared.Any(d => string.Equals(d.Commit, rowCommit, StringComparison.OrdinalIgnoreCase) && (d.Tfm.Length == 0 || (rowTfm.Length > 0 && string.Equals(d.Tfm, rowTfm, StringComparison.OrdinalIgnoreCase))));

        // Read once, by scan directory. A commit on the fact identifies the scan,
        // not the build. A legacy mtime verdict cannot certify the latter.
        static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        var buildRevisions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (dir, manifest) in manifests)
        {
            var path = Path.Combine(dir, "scan-estate.json");
            if (!File.Exists(path)) continue;
            try
            {
                var meta = JsonSerializer.Deserialize<ScanEstate.CacheMeta>(File.ReadAllText(path), JsonOpts);
                if (meta is { SchemaVersion: "scan-estate-cache.v2", ScanMode: "worktree", StaleScan: false,
                    IndexDepsJson: true, BuildFreshness: "fresh-by-build", BuiltRevision: { Length: > 0 } revision } &&
                    ScanEstate.HasContentFingerprint(meta.DepsFingerprint) &&
                    revision != "unknown" && revision == manifest?.CommitSha)
                    buildRevisions[dir] = revision;
            }
            catch (JsonException) { /* malformed cache metadata cannot confer freshness */ }
        }
        // The downstream freshness file is repo-wide. Never lend a sibling scan's
        // proof to an unbound output, even when both scans name the same HEAD.
        var verifiedBuilds = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "PackageReferenced" || Prop(f, "manifestKind") != "deps.json" || !ReadsAsNuGet(f)) continue;
            var key = RepoKey(f, manifest);
            var verified = buildRevisions.TryGetValue(dir, out var revision) && revision == f.CommitSha
                && (!f.Properties!.ContainsKey("freshness") || Prop(f, "freshness") is "unknown" or "fresh")
                && (!f.Properties.ContainsKey("buildCommitSha") || Prop(f, "buildCommitSha") == "unknown" || Prop(f, "buildCommitSha") == revision)
                && Digest(Prop(f, "manifestSha256"));
            verifiedBuilds[key] = verified && verifiedBuilds.GetValueOrDefault(key, true);
        }
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "PackageReferenced") continue;
            var mk = Prop(f, "manifestKind");
            var pkg = Prop(f, "packageName", "package", "name");
            if (string.IsNullOrEmpty(pkg)) continue;
            if (!ReadsAsNuGet(f)) continue; // counted where the row would have been read
            if (mk == "packages.lock.json" || mk == "deps.json")
            {
                if (Prop(f, "dependencyRelation") != "direct") continue;
                if (mk == "deps.json" && !verifiedBuilds.GetValueOrDefault(RepoKey(f, manifest))) continue;
                var lk = (RepoKey(f, manifest), pkg.ToLowerInvariant());
                var lockPath = mk == "deps.json" ? Prop(f, "manifestPath") ?? f.Evidence?.FilePath ?? "" : Prop(f, "lockfilePath") ?? f.Evidence?.FilePath ?? "";
                (resolvedDirect.TryGetValue(lk, out var list2) ? list2 : resolvedDirect[lk] = new()).Add((lockPath, Prop(f, "targetFramework") ?? "", f.CommitSha == "unknown" ? "" : f.CommitSha ?? "", mk == "deps.json"));
                continue;
            }
            if (mk != "packages.config" && ExplicitDeclaration(ExtractorOf(f), f.Properties) == "include")
            {
                explicitIncludes.Add(f);
                var dk = (RepoKey(f, manifest), OwnerOf(f), pkg.ToLowerInvariant());
                (declaredRefs.TryGetValue(dk, out var declarations) ? declarations : declaredRefs[dk] = new()).Add((f.CommitSha == "unknown" ? "" : f.CommitSha ?? "", Prop(f, "targetFramework") ?? ""));
            }
        }
        var operationRows = new Dictionary<string, List<Fact>>();            // repo → the operations the scan keeps for audit only (TraceMap #1026)
        var unqualifiedRows = new Dictionary<string, List<Fact>>();          // repo → the rows that cannot establish consumption
        var unqualifiedExtractors = new Dictionary<string, List<(Fact Row, string Extractor)>>(); // repo → the extractor version behind each such row
        var unqualifiedWhyOf = new Dictionary<(string Repo, Fact Row), string>(); // a row left unqualified beside a resolved direct row → which condition failed
        foreach (var (f, manifest, dir) in allFacts)
        {
            if ((f.FactType is "TargetFrameworkDeclared" or "ProjectDeclared" or "SolutionDeclared") && !StructureIsNuGet(f)) { NotRead(RepoKey(f, manifest), f, "project"); continue; }
            if (f.FactType == "TargetFrameworkDeclared")
            {
                // tracemap already splits TargetFrameworks on ';' (one fact per framework);
                // splitting here too is belt-and-braces against contract drift — each piece is
                // what the csproj declared
                var tfm2 = Prop(f, "targetFramework");
                if (!string.IsNullOrWhiteSpace(tfm2))
                {
                    var fwKey = RepoKey(f, manifest);
                    if (!repoFrameworks.TryGetValue(fwKey, out var fwSet)) repoFrameworks[fwKey] = fwSet = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var piece in tfm2.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        fwSet.Add(piece);
                    // per PROJECT when the fact names one (it always carries the project's path as
                    // its span): a framework no project is attributed to stays repo-level only
                    var fwProject = TextEl(f.ProjectPath) ?? f.Evidence?.FilePath;
                    if (!string.IsNullOrWhiteSpace(fwProject))
                        foreach (var piece in tfm2.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            StructureProject(fwKey, fwProject).Add(piece);
                }
                continue;
            }
            if (f.FactType == "ProjectDeclared")
            {
                var pj = Prop(f, "path") ?? TextEl(f.ProjectPath) ?? f.Evidence?.FilePath;
                if (!string.IsNullOrWhiteSpace(pj)) { StructureProject(RepoKey(f, manifest), pj); inventoried.Add((RepoKey(f, manifest), pj)); } // present with no framework yet: a project that declared none that was evidenced
                continue;
            }
            if (f.FactType == "SolutionDeclared")
            {
                var sln = Prop(f, "path") ?? f.Evidence?.FilePath;
                if (!string.IsNullOrWhiteSpace(sln))
                {
                    var slnKey = RepoKey(f, manifest);
                    if (!structure.TryGetValue(slnKey, out var slnRepo)) structure[slnKey] = slnRepo = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                    slnRepo.Solutions.Add(sln);
                }
                continue;
            }
            if (f.FactType != "PackageReferenced" && f.FactType != "NuGetPackageOperation") continue; // an operation the scan did not qualify as a declaration is kept as audit and edit-site evidence
            var mk = Prop(f, "manifestKind");
            if (mk == "packages.lock.json" || mk == "deps.json") continue; // resolution evidence, handled as lockfile-class rows (SPEC-019 §4: build output is NEVER a consumer declaration — it would fabricate rule-b edges, CPM correlations, and apply sites inside bin/)

            var isOperation = f.FactType == "NuGetPackageOperation"; // TraceMap #1026: an operation the scan keeps for audit only
            var key = RepoKey(f, manifest);
            var pkg = Prop(f, "packageName", "package", "name");
            if (string.IsNullOrEmpty(pkg)) { ingestGaps.Add($"skipped fact {f.FactId}: no packageName"); repoIngestGaps.Add((key, $"skipped fact {f.FactId}: no packageName")); continue; }

            if (!ReadsAsNuGet(f)) { NotRead(key, f, isOperation ? "operation row" : "reference row"); continue; }
            TakenAt(key, f.CommitSha);

            // what makes this row evidence of MEMBERSHIP (see the eligibility note above the loop)
            string eligibility;
            var unqualifiedWhy = ""; // when a resolved direct row exists for this package but did not qualify the row: which condition failed
            if (mk == "packages.config") eligibility = Eligibility.Declared; // that format has no modification operation — an entry is a reference
            else if (explicitIncludes.Contains(f)) eligibility = Eligibility.Declared;
            else if (isOperation) eligibility = Eligibility.Unqualified; // the scan stated it: a modification, a removal, a guarded or unresolvable site — never a declaration
            else if (Corroborated(key, OwnerOf(f), pkg, f.CommitSha == "unknown" ? "" : f.CommitSha ?? "", Prop(f, "targetFramework") ?? "", out unqualifiedWhy) || DeclaredFor(key, OwnerOf(f), pkg, f.CommitSha == "unknown" ? "" : f.CommitSha ?? "", Prop(f, "targetFramework") ?? "")) eligibility = Eligibility.Corroborated;
            else eligibility = Eligibility.Unqualified; // edit-site metadata only — kept, never a consumer

            var version = Prop(f, "version");
            var versionOverrideEarly = Prop(f, "versionOverride");
            string constraint;
            if (versionOverrideEarly is not null)
            {
                // An explicit override IS the constraint for this project — NuGet semantics: the
                // override outranks both the central pin and any in-file Version (PR14 Q2).
                constraint = versionOverrideEarly;
            }
            else if (version is null || version == "")
            {
                // CPM central version or redacted — constraint not evidenced AT THE REFERENCE SITE.
                // Under CPM this is the NORMAL shape (version lives in Directory.Packages.props); the
                // central-pin correlation below decides whether the constraint is evidenced after all,
                // so the gap decision is DEFERRED — emitting it here kept every CPM repo in "gaps"
                // coverage forever, which blocks not-affected classification and inflates unknowns
                // (found on the real 130-repo estate run, 2026-10-20: "lots of warnings... for
                // probably all of the repos"). Redacted (hashed) versions carry their own marker.
                var vh = Prop(f, "versionHash");
                constraint = vh is not null ? $"redacted:{vh.Replace("version-hash:", "")}" : "";
                if (constraint == "" && eligibility != Eligibility.Unqualified) deferredUnevidenced.Add((key, pkg!, f.FactId!)); // an unqualified row is not consumer evidence: its own diagnostic below covers it
            }
            else constraint = version;

            var format = mk switch
            {
                "packages.config" => "packages.config",
                _ => "packagereference", // csproj is the only remaining kind for NuGet
            };
            var constraintSource = mk == "packages.config" ? "packages.config" : "Project";
            // SPEC-009 §3a: an explicit per-project override becomes its own constraint source; the
            // override value replaces the (empty under CPM) declared constraint.
            if (versionOverrideEarly is not null)
            {
                constraintSource = "VersionOverride"; // constraint already set to the override above
            }
            var tfm = Prop(f, "targetFramework");
            var path = f.Evidence?.FilePath ?? "unknown-path";
            var sha = f.CommitSha == "unknown" ? null : f.CommitSha;
            var startLine = f.Evidence?.StartLine;
            var endLine = f.Evidence?.EndLine;
            if (startLine is not null && endLine is not null && endLine == startLine) endLine = null; // one-line span ⇒ omitted

            var fact = new Fact
            {
                Repo = key, PackageId = pkg!, DeclaredConstraint = constraint,
                Format = format, ConstraintSource = constraintSource,
                Tfm = tfm, CommitSha = sha, Path = path,
                Line = startLine, EndLine = endLine,
                Projects = mk == "packages.config" ? new List<string>() : new List<string> { OwnerOf(f) }, // the project that owns the reference; the site may be an imported file
                Eligibility = eligibility,
                Operation = Prop(f, "operation") is { } stated && (isOperation || Eligibility.StatesOperations(ExtractorOf(f))) ? stated : null, // stated by the draft extractor on a declaration and on an operation row alike
                OperationReason = isOperation ? Prop(f, "reason") : null,
                Guards = isOperation ? Prop(f, "guards") : null,
            };
            if (!evidence.TryGetValue(key, out var list)) evidence[key] = list = new();
            // SPEC-009 §3a occurrence-preserving dedup: one row per site and owning project — the same
            // package twice in one project (conditional duplicates, same-line cases) keeps each site.
            // Only an exact duplicate collapses. Two scans may describe one site at one revision and one
            // target — an older extractor's row beside a newer one's: both stay on disk, and a reader
            // takes the row that states more (Eligibility.StrongestPerSite). A row taken at another
            // revision, or for another target, is another site and never merges with this one.
            if (!list.Any(x => Eligibility.SameStatement(x, fact))) list.Add(fact); // a weaker statement of a site already on disk is a source row too: it stays
            if (fact.Eligibility == Eligibility.Unqualified)
            {
                if (unqualifiedWhy.Length > 0) unqualifiedWhyOf[(key, fact)] = unqualifiedWhy;
                var audit = isOperation ? (operationRows.TryGetValue(key, out var opRows) ? opRows : operationRows[key] = opRows = new())
                                        : (unqualifiedRows.TryGetValue(key, out var uqRows) ? uqRows : unqualifiedRows[key] = uqRows = new());
                audit.Add(fact);
                if (!isOperation && ExtractorOf(f) is { } extractor)
                    (unqualifiedExtractors.TryGetValue(key, out var extractorRows) ? extractorRows : unqualifiedExtractors[key] = extractorRows = new()).Add((fact, extractor));
            }
        }
        foreach (var kv in evidence) kv.Value.Sort((a, b) => string.CompareOrdinal(a.PackageId + "\0" + a.Path + "\0" + Ord2(a.Line) + "\0" + Ord2(a.EndLine), b.PackageId + "\0" + b.Path + "\0" + Ord2(b.Line) + "\0" + Ord2(b.EndLine)));
        static string Ord2(int? n) => n?.ToString() ?? "";

        // The diagnostic, one per repo — never silent. These rows are on disk as edit-site metadata,
        // but they are not consumer evidence until the repo is rescanned with an extractor that states
        // the operation, or a resolved direct dependency corroborates them. Coverage cannot read clean
        // over them: a repo that loses a consumer this way must not look like clean coverage.
        // Written from the rows that survived dedup (a Fact is its own identity): a row a newer scan
        // superseded is not on disk and is not diagnosed.
        // "surviving" is what a reader sees: the row that states the most at its site
        var readAs = new Dictionary<string, HashSet<Fact>>();
        bool Surviving(string repo, Fact row) => evidence.TryGetValue(repo, out var kept) && (readAs.TryGetValue(repo, out var rows2) ? rows2 : readAs[repo] = Eligibility.StrongestPerSite(kept).ToHashSet()).Contains(row);
        foreach (var (repo, rows) in unqualifiedRows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var packages = rows.Where(r => Surviving(repo, r)).Select(r => r.PackageId).ToList();
            if (packages.Count == 0) continue;
            var names = packages.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var extractors = unqualifiedExtractors.GetValueOrDefault(repo) is { } extractorRows ? string.Join(", ", extractorRows.Where(p => Surviving(repo, p.Row)).Select(p => p.Extractor).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) : "";
            if (extractors.Length == 0) extractors = "no extractor version on the row";
            // the withdrawal, counted: rows that sit beside a resolved direct row of their package and were still not qualified, by the condition that failed
            var unmet = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in rows.Where(r => Surviving(repo, r) && unqualifiedWhyOf.ContainsKey((repo, r))))
                foreach (var condition in unqualifiedWhyOf[(repo, r)].Split("; ")) unmet[condition] = unmet.GetValueOrDefault(condition) + 1;
            var unmetText = unmet.Count == 0 ? "" : $" — {unmet.Values.Sum()} of them beside a resolved direct row that does not qualify them: {string.Join(", ", unmet.Select(kv => $"{kv.Key} ({kv.Value})"))}";
            repoIngestGaps.Add((repo, $"{packages.Count} package reference(s) cannot establish consumption ({string.Join(", ", names.Take(6))}{(names.Count > 6 ? $" … +{names.Count - 6} more" : "")}) — no qualified PackageReference Include evidence (extractors: {extractors}; requires project-file/0.5.0 or project-file/0.5.1 and declarationEligibility=declared); not consumer evidence until rescanned with a qualifying extractor or corroborated by a resolved direct row of the same revision, project and target{unmetText}"));
        }
        // TraceMap #1026: the scan states the operation and does not qualify the site as a declaration. Nothing
        // disappears — the rows are on disk as audit and edit-site evidence, and the repository's coverage names them.
        foreach (var (repo, rows) in operationRows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var operations = rows.Where(r => Surviving(repo, r)).Select(r => $"{r.PackageId} {r.Operation ?? "operation"} ({r.OperationReason ?? "unqualified"})").ToList();
            if (operations.Count == 0) continue;
            var shown = operations.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            repoIngestGaps.Add((repo, $"{operations.Count} package operation(s) the scan does not qualify as declarations ({string.Join(", ", shown.Take(6))}{(shown.Count > 6 ? $" … +{shown.Count - 6} more" : "")}) — audit and edit-site evidence only, never consumer evidence"));
        }
        var unqualifiedCount = unqualifiedRows.Sum(kv => kv.Value.Count(r => Surviving(kv.Key, r)));
        if (unqualifiedCount > 0)
            Console.Error.WriteLine($"note: {unqualifiedCount} package reference row(s) in {unqualifiedRows.Count(kv => kv.Value.Any(r => Surviving(kv.Key, r)))} repo(s) cannot establish consumption — missing qualified PackageReference Include evidence; they are edit-site metadata only until a qualifying rescan or a resolved direct dependency (see each repo's coverage)");

        // ---- central package management pins (SPEC-009 §3a) ----
        // CentralPackageVersionDeclared facts map onto the CPM fact shape the planner already speaks (F7).
        // Correlation: a pin is emitted ONLY when the same repo carries a NON-LOCKFILE reference fact for
        // the same package — lockfile rows are resolutions, not consumer declarations, and an unused pin
        // must never fabricate a consumer edge (rule b) or an unnecessary edit.
        var unusedPins = 0;
        var pinEvidenced = new HashSet<(string Repo, string Pkg)>(); // (repoKey, lowercased pkg) — a central pin evidences this reference's constraint
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "CentralPackageVersionDeclared") continue;
            var key = RepoKey(f, manifest);
            if (!ReadsAsNuGet(f)) { NotRead(key, f, "central pin"); continue; }
            TakenAt(key, f.CommitSha);
            var pkg = Prop(f, "packageName", "package", "name");
            if (string.IsNullOrEmpty(pkg)) { ingestGaps.Add($"skipped central pin fact {f.FactId}: no packageName"); repoIngestGaps.Add((key, $"skipped central pin fact: no packageName")); continue; }
            var version = Prop(f, "version");
            if (version is not null && f.Properties is not null && f.Properties.TryGetValue("version", out var vEl) && vEl.ValueKind != JsonValueKind.String)
                version = null; // hashed/unsafe versions never become constraints
            if (string.IsNullOrEmpty(version)) { ingestGaps.Add($"central pin fact {f.FactId}: pin version not evidenced — {pkg}"); repoIngestGaps.Add((key, $"central pin version not evidenced: {pkg}")); continue; }

            // only a reference row that ESTABLISHES membership may consume a pin: an unqualified row
            // (the scanner could not say Include from Update) leaves the pin unused
            var referencingRows = evidence.TryGetValue(key, out var repoFacts)
                ? Eligibility.StrongestPerSite(repoFacts).Where(x => x.PackageId == pkg && x.ConstraintSource != "Directory.Packages.props" && Eligibility.IsConsumerEvidence(x, Eligibility.ScannerSource)
                      && f.CommitSha is { Length: > 0 } pinRevision && pinRevision != "unknown" && string.Equals(x.CommitSha, pinRevision, StringComparison.OrdinalIgnoreCase)).ToList() // a pin feeds a reference taken at the same revision, and no other
                : [];
            var referenced = referencingRows.Count > 0;
            if (!referenced) { unusedPins++; ingestGaps.Add($"central pin {pkg} {version} in {key}: no non-lockfile reference consumes it — not emitted (an unused pin is not consumer evidence)"); repoIngestNotes.Add((key, $"unused central pin skipped: {pkg} {version} (no reference consumes it)")); continue; }

            var path = f.Evidence?.FilePath ?? "unknown-path";
            var startLine = f.Evidence?.StartLine;
            var endLine = f.Evidence?.EndLine;
            if (startLine is not null && endLine is not null && endLine == startLine) endLine = null;
            var referencing = referencingRows.Select(x => x.Projects.FirstOrDefault() ?? x.Path).Distinct().OrderBy(p2 => p2, StringComparer.Ordinal).ToList(); // the projects whose references this pin feeds
            pinEvidenced.Add((key, pkg.ToLowerInvariant())); // the pin IS the constraint for these references (NuGet CPM semantics)
            var fact = new Fact
            {
                Repo = key, PackageId = pkg!, DeclaredConstraint = version,
                Format = "cpm", ConstraintSource = "Directory.Packages.props",
                CommitSha = f.CommitSha == "unknown" ? null : f.CommitSha, Path = path,
                Line = startLine, EndLine = endLine,
                Projects = referencing, // fan-out: the projects whose references this pin feeds
                Eligibility = Eligibility.Derived, // membership is carried by the reference rows that cite it
            };
            if (!evidence.TryGetValue(key, out var list)) evidence[key] = list = new();
            if (!list.Any(x => x.PackageId == pkg && x.Path == path && x.Line == startLine && x.DeclaredConstraint == version)) list.Add(fact); // occurrence-preserving (conditional duplicate pins)
        }
        foreach (var kv in evidence) kv.Value.Sort((a, b) => string.CompareOrdinal(a.PackageId + "\0" + a.Path + "\0" + Ord2(a.Line) + "\0" + Ord2(a.EndLine), b.PackageId + "\0" + b.Path + "\0" + Ord2(b.Line) + "\0" + Ord2(b.EndLine)));
        if (unusedPins > 0) Console.Error.WriteLine($"note: {unusedPins} central pin(s) skipped — no non-lockfile reference consumes them (not consumer evidence; no edit needed for the delta)");

        // resolve the deferred constraint gaps: a reference with no inline version whose (repo, package)
        // carries a central pin IS evidenced (the pin is the constraint — NuGet CPM semantics); only the
        // references with NO correlating pin stay honest gaps (truly unevidenced or redacted-without-hash)
        foreach (var (rKey, rPkg, rFid) in deferredUnevidenced)
            if (!pinEvidenced.Contains((rKey, rPkg.ToLowerInvariant())))
            {
                ingestGaps.Add($"fact {rFid} in {rKey}: constraint not evidenced (no version on the reference and no central pin for it) — {rPkg}"); // repo NAMED: 130-repo estates cannot triage anonymous fact ids
                repoIngestGaps.Add((rKey, $"constraint not evidenced: {rPkg}"));
            }

        // ---- lockfile rows (SPEC-007: keyed by (lockfile, tfm, packageId), emitted as v1) ----
        var lockfiles = new Dictionary<string, List<LockRow>>(StringComparer.Ordinal);
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "PackageReferenced") continue;
            var factKind = Prop(f, "manifestKind");
            if (factKind != "packages.lock.json" && factKind != "deps.json") continue;
            var key = RepoKey(f, manifest);
            if (!ReadsAsNuGet(f)) { NotRead(key, f, "lockfile row"); continue; }
            TakenAt(key, f.CommitSha);
            var pkg = Prop(f, "packageName", "package", "name");
            if (string.IsNullOrEmpty(pkg)) { ingestGaps.Add($"skipped lockfile fact {f.FactId}: no packageName"); repoIngestGaps.Add((key, $"skipped lockfile fact: no packageName")); continue; }
            var relation = Prop(f, "dependencyRelation") ?? "unknown";
            var resolved = Prop(f, "resolvedVersion") ?? "";
            var namesStr = Prop(f, "dependencyNames"); // comma-joined string, or null/empty
            var tfm = Prop(f, "targetFramework") ?? "";
            var lockfilePath = factKind == "deps.json"
                ? Prop(f, "manifestPath") ?? f.Evidence?.FilePath ?? "" // SPEC-019 §4: deps.json rows key on the build-output manifest path
                : Prop(f, "lockfilePath") ?? f.Evidence?.FilePath ?? "";
            if (lockfilePath == "")
            { ingestGaps.Add($"skipped lockfile fact {f.FactId}: no lockfilePath — {pkg}"); repoIngestGaps.Add((key, $"skipped lockfile fact: no lockfilePath — {pkg}")); continue; }
            if (resolved == "")
            { ingestGaps.Add($"lockfile fact {f.FactId}: resolved version not evidenced — {pkg}"); repoIngestGaps.Add((key, $"resolved version not evidenced: {pkg}")); }

            var row = new LockRow
            {
                PackageId = pkg!,
                Type = relation switch { "direct" => "direct", "transitive" => "transitive", _ => "unknown" },
                Version = string.IsNullOrEmpty(resolved) ? null : resolved,
                Via = null, // derived below from parent rows' dependencyNames (same lockfile+tfm group only)
                Names = namesStr, // preserve the comma-joined string; planner treats it as child detail
                Lockfile = lockfilePath,
                Tfm = tfm,
                Provenance = factKind == "deps.json"
                    ? new RowProvenance
                    {
                        // SPEC-019 §4: upstream's reserved placeholders pass through UNTOUCHED — ua never overwrites them
                        ManifestSha256 = Prop(f, "manifestSha256") ?? "",
                        Freshness = Prop(f, "freshness") ?? "unknown",
                        BuildCommitSha = Prop(f, "buildCommitSha") ?? "unknown",
                    }
                    : null,
                // dependency-graph v0 §13C: upstream emits a lockfile entry's child count only when it
                // is above zero — absent means zero there. It is what lets the graph tell "no children"
                // from "children were bounded out of the fact" (upstream then omits dependencyNames).
                // deps.json rows state no child detail at all: null.
                DependencyCount = factKind == "packages.lock.json"
                    ? (int.TryParse(Prop(f, "dependencyCount"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var depCount) ? depCount : 0)
                    : null,
            };
            if (!lockfiles.TryGetValue(key, out var rows)) lockfiles[key] = rows = new();
            // Row identity = (lockfile, tfm, packageId). Cross-lockfile/cross-TFM disagreement is legal
            // (findings, not errors); two rows for ONE resolution group must be identical in every field.
            // packageId compares OrdinalIgnoreCase: NuGet ids are case-insensitive, so case variants of one
            // id in one resolution group are the SAME key (Kiro post-merge verification, 2026-10-03) — and
            // since the fields then differ (case included), SameRow rejects them as conflicting evidence.
            var existing = rows.FirstOrDefault(r => string.Equals(r.PackageId, pkg, StringComparison.OrdinalIgnoreCase) && Ord(r.Lockfile) == Ord(lockfilePath) && Ord(r.Tfm) == Ord(tfm));
            if (existing is null)
                rows.Add(row);
            else if (!SameRow(existing, row))
            {
                Console.Error.WriteLine($"error: package {pkg} in repo {key} has conflicting facts for one resolution group ({lockfilePath}, {tfm}): {DescribeRow(existing)} vs {DescribeRow(row)}; a single (lockfile, TFM, package) resolution cannot disagree with itself — same repo passed to ingest twice (two scans / two commits) is the usual cause; otherwise check for malformed scan facts");
                return 4;
            }
        }
        // said once per repository: the rows ua does not read, and a repository taken at more than one revision
        foreach (var (repo, byWhat) in notRead.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            repoIngestGaps.Add((repo, $"{byWhat.Values.Sum()} row(s) not read — another ecosystem, or no ecosystem and no NuGet manifest ({string.Join(", ", byWhat.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Value} {kv.Key}"))}) — ua reads NuGet rows only; nothing here is qualified, owned or pinned by them"));
        var notReadTotal = notRead.Sum(kv => kv.Value.Values.Sum());
        if (notReadTotal > 0)
            Console.Error.WriteLine($"note: {notReadTotal} row(s) of another ecosystem, or naming no NuGet manifest, not read in {notRead.Count} repo(s) — ua reads NuGet rows only (see each repo's coverage)");
        foreach (var (repo, byRevision) in takenAt.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (byRevision.Count == 1 && unversioned.Contains(repo) && lockfiles.TryGetValue(repo, out var uncertain))
            {
                uncertain.Clear();
                repoIngestGaps.Add((repo, "lock rows withheld: versioned and unversioned evidence cannot establish a common revision"));
            }
            if (byRevision.Count < 2) continue;
            // v2 lock rows have no revision. Even a lock-only second scan must not
            // qualify or schedule a repository against the other scan's declarations.
            if (lockfiles.TryGetValue(repo, out var ambiguousLocks)) ambiguousLocks.Clear();
            var shown = byRevision.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key[..Math.Min(12, kv.Key.Length)]} ({kv.Value} row(s))");
            repoIngestGaps.Add((repo, $"evidence taken at {byRevision.Count} revisions — {string.Join(", ", shown)}: ua plans one revision of a repository; none of these rows is planned, classified or edited until one snapshot is ingested"));
        }
        var spanning = takenAt.Count(kv => kv.Value.Count > 1);
        if (spanning > 0) Console.Error.WriteLine($"note: {spanning} repo(s) whose evidence was taken at more than one revision — nothing is planned from them until one snapshot is ingested (see each repo's coverage)");

        // Sort to canonical order FIRST (SPEC-007 §8.1) so every downstream FirstOrDefault —
        // including via-parent selection below — is a function of canonical order, never input fact order.
        foreach (var kv in lockfiles) kv.Value.Sort(RowOrder);
        // Derive via: a TRANSITIVE row's parent is a direct row in the SAME (lockfile, tfm) group whose
        // dependencyNames contains the child. Cross-lockfile parenting is never inferred (SPEC-007 §4).
        // When several direct parents name the same child, the canonically-first (packageId-ordinal) parent wins.
        foreach (var (repo, rows) in lockfiles)
        {
            foreach (var row in rows.Where(r => r.Type == "transitive"))
            {
                var parent = rows.FirstOrDefault(r => r.Type == "direct" && r.PackageId != row.PackageId
                    && Ord(r.Lockfile) == Ord(row.Lockfile) && Ord(r.Tfm) == Ord(row.Tfm)
                    && (r.Names as string ?? "").Split(',').Select(n => n.Trim()).Contains(row.PackageId));
                if (parent is not null) row.Via = parent.PackageId;
            }
        }

        // SPEC-008: the multi-repo typed error (PR #6 B2's exit 2) is retired —
        // every repo with lockfile facts flows into one lockfile-rows.v2 output.

        // ---- coverage: SPEC-015 — package-relevant gaps vs compile-health notes ----
        // One classifier, one place. Structural (gapKind/diagnosticKind/ruleId); unknown => Gap.
        var coverage = new List<ScanCoverage>();
        foreach (var (key, (label, manifest)) in repoKeys)
        {
            var gaps = new List<string>();
            var notes = new List<string>();

            void AddGap(string g) { if (!gaps.Contains(g)) gaps.Add(g); }
            void AddNote(string n) { if (!notes.Contains(n)) notes.Add(n); }

            // Fact-level first (so manifest knownGaps can join against classified facts)
            var factClassifications = new Dictionary<(string Dir, string Message), bool>();
            // Scanner summaries can precede their backing facts. Match only restatements
            // derived from a typed source gap in the same scan, never a message alone.
            var echoes = new HashSet<(string Dir, string Message)>();
            var decisions = new List<(string Dir, string Message, bool? Note)>();
            foreach (var (f, manifest2, dir) in allFacts)
            {
                if (f.FactType != "AnalysisGap" || RepoKey(f, manifest2) != key) continue;
                var msg = Prop(f, "message") ?? Prop(f, "gapKind") ?? "analysis gap";
                var gapKind = Prop(f, "gapKind");
                var diagnosticKind = Prop(f, "diagnosticKind");
                var ruleId = f.RuleIdProp ?? "";
                var sourceOnly = (ruleId, gapKind) switch
                {
                    ("csharp.semantic.propertymapping-gap.v1", "PropertyMappingShapeUnsupported" or "PropertyMappingTruncated") => true,
                    ("csharp.razor.semantic-model-binding-gap.v1", "RazorBindingTypeUnavailable") => true,
                    ("database.sql.text.v1", "dynamic-sql-boundary") => true,
                    ("message.surface.gap.v1", "message-surface") => true,
                    ("dotnet.semantic.linq-pipeline.v1", "linq-pipeline-datatable-asenumerable-identity"
                        or "linq-pipeline-asenumerable-source-required" or "linq-pipeline-framework-overload-or-identity") => true,
                    _ => false
                };
                if (sourceOnly)
                {
                    if (ruleId == "csharp.semantic.propertymapping-gap.v1")
                        echoes.Add((dir, $"Direct property-mapping coverage reduced: {gapKind}."));
                    if (ruleId == "csharp.razor.semantic-model-binding-gap.v1")
                        echoes.Add((dir, $"Semantic Razor model-binding coverage reduced: {gapKind}."));
                    // The generic Roslyn summary identifies no specific source rule.
                }
                bool? isNote;
                if (gapKind is not null && gapKind.StartsWith("deps-json-", StringComparison.Ordinal))
                    isNote = gapKind == "deps-json-not-found"; // SPEC-019 §4: no build output = the expected never-built state (Note); every other deps-json-* = evidence lost (Gap)
                else if (gapKind is not null && (gapKind.Contains("packages-lock", StringComparison.Ordinal)
                         || gapKind.StartsWith("ci-workflow-", StringComparison.Ordinal)))
                    isNote = false; // lockfile or CI producer evidence loss
                else if (gapKind == "scan-profile-reduced-coverage")
                    isNote = ruleId == "repo.manifest.v1" && Prop(f, "scanProfile") == "package-evidence"
                        && manifest2?.ScanProfile == "package-evidence" && manifest2.AnalysisLevel == "Level2PackageEvidenceReduced";
                else if (sourceOnly)
                    isNote = true;
                else if (gapKind is "CompilationDiagnostic" or "WorkspaceDiagnostic" or "SdkResolutionFailed")
                    isNote = true; // compile/build health
                else if (diagnosticKind is "workspace" or "compilation")
                    isNote = true; // the fact declares its own kind (e.g. MSBuildRegistrationFailed)
                else if (gapKind is null && diagnosticKind is null && ruleId.StartsWith("repo.manifest.v1", StringComparison.Ordinal)
                         && (msg.StartsWith("Compiler diagnostic category:", StringComparison.Ordinal) || msg.StartsWith("Workspace diagnostic category:", StringComparison.Ordinal)))
                    isNote = true; // manifest-extractor echo of compile/build health
                else if (gapKind is null && diagnosticKind is null && ruleId.StartsWith("csharp.syntax.", StringComparison.Ordinal))
                    isNote = true; // syntax-level diagnostic — the broken-.cs-file case
                else if (gapKind is null && diagnosticKind is null && ruleId == "repo.manifest.v1")
                    isNote = null; // resolve the summary after collecting all structural facts
                else
                    isNote = false; // conservative default: unknown problems block
                decisions.Add((dir, msg, isNote));
            }

            foreach (var (dir, message, classified) in decisions)
            {
                var note = classified ?? echoes.Contains((dir, message));
                // A manifest can restate only its own scan's facts. A conflicting gap wins in either order.
                var identity = (dir, message);
                factClassifications[identity] = note && factClassifications.GetValueOrDefault(identity, true);
                if (note) AddNote(message); else AddGap(message);
            }
            // Manifest-level honesty — EVERY manifest for this repo key (explicitly combined
            // snapshots each carry their own; a later snapshot's problems must not vanish)
            foreach (var (dir, m) in manifests)
                if (m is not null && RepoKey(new TmFact { Repo = m.RepoName ?? "" }, m) == key)
                {
                    if (m.BuildStatus is { } bs && bs != "Succeeded")
                        AddNote($"scan buildStatus: {bs}"); // compile/build health (SPEC-015)
                    if (m.AnalysisLevel is { } al && al != "Level1SemanticAnalysis")
                        AddNote($"analysisLevel: {al}"); // semantic depth — V0 never consumes semantic tiers
                    if (m.KnownGaps is { } kg)
                        foreach (var g in kg)
                        {
                            // structural join: the manifest RESTATES a fact we already classified
                            if (factClassifications.GetValueOrDefault((dir, g))) AddNote(g);
                            else AddGap(g); // opaque to us — conservative
                        }
                }
            // No facts at all?
            if (!evidence.ContainsKey(key) && !lockfiles.ContainsKey(key) && !allFacts.Any(x3 => x3.fact.FactType == "PackageProduced" && RepoKey(x3.fact, x3.manifest) == key))
                AddGap("no facts emitted by tracemap");

            // The output has no directory dimension. Never report the same text as both severities.
            notes.RemoveAll(gaps.Contains);
            coverage.Add(new ScanCoverage
            {
                Repo = key,
                Status = gaps.Count == 0 ? "complete" : "gaps", // notes never affect status
                Gaps = gaps,
                Notes = (notes.Concat(repoIngestNotes.Where(g => g.Key == key).Select(g => g.Value)).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList() is { Count: > 0 } listed) ? listed : null,
            });
        }

        // ---- validate delta before writing anything (M1) ----
        // (deltaFile/hasDelta declared at the top of the run — the note for the delta-less
        // estate-first flow prints there, before the work begins)

        // B1(b): PackageProduced facts from the scan become producer entries — the scan joins the
        // sidecar as a producer source. Sidecar entries are preserved verbatim; scan entries are
        // added only when the sidecar doesn't already claim that (repo, package). publicationStatus
        // is unknown from a declaration (no publish proof) — never invented.
        var producedProducers = new List<ProducerEntry>();
        var producerClaims = new List<ProducerClaim>(); // dependency-graph v0 §13A: the pre-fusion rows
        foreach (var (f, manifest, dir) in allFacts)
        {
            if (f.FactType != "PackageProduced") continue;
            var key = RepoKey(f, manifest);
            var pkg = Prop(f, "packageName", "package", "name");
            if (string.IsNullOrEmpty(pkg)) { ingestGaps.Add($"skipped PackageProduced fact {f.FactId}: no packageName"); repoIngestGaps.Add((key, $"skipped PackageProduced fact: no packageName")); continue; }
            var ecosystem = Prop(f, "ecosystem", "packageManager");
            if (ecosystem is not null && ecosystem != "nuget")
            { ingestGaps.Add($"skipped PackageProduced fact {f.FactId}: ecosystem '{ecosystem}' not supported in V0 (nuget only)"); repoIngestGaps.Add((key, $"PackageProduced ecosystem '{ecosystem}' not supported")); continue; }
            var pv = Prop(f, "version");
            if (f.Properties is not null && f.Properties.TryGetValue("version", out var pvEl) && pvEl.ValueKind != JsonValueKind.String)
            { pv = null; ingestGaps.Add($"PackageProduced fact {f.FactId}: version unevidenced (hashed/unsafe) — {pkg}"); repoIngestGaps.Add((key, $"producer version unevidenced: {pkg}")); }
            // SPEC-020 §2b consuming contract (tracemap #851): the fact's provenance property is
            // sourceKind — "ci-workflow" ⇒ ci-defined (workflow pack definitions; version may be
            // absent = unresolvable template, honest), anything else ⇒ project-declared.
            // (PR7 Baz r2) shape validation: a present-but-non-string sourceKind, or a ci-workflow claim
            // without its contract companions (manifestKind=github-workflow AND a workflowPath — the
            // extractor always emits both), is a malformed/fabricated CI claim — a typed skip, never a
            // silent reclassification that could outrank (or hide behind) genuine project evidence.
            string? sourceKind = null;
            var malformedCi = false;
            if (f.Properties is not null && f.Properties.TryGetValue("sourceKind", out var skEl))
            {
                if (skEl.ValueKind != JsonValueKind.String) { malformedCi = true; }
                else sourceKind = skEl.GetString();
            }
            var ciDefined = sourceKind == "ci-workflow";
            if (ciDefined && (Prop(f, "manifestKind") != "github-workflow" || Prop(f, "workflowPath") is null)) malformedCi = true;
            if (malformedCi)
            { ingestGaps.Add($"skipped PackageProduced fact {f.FactId}: malformed ci-workflow claim (sourceKind must be a string; ci-workflow requires manifestKind 'github-workflow' and a workflowPath)"); repoIngestGaps.Add((key, "skipped PackageProduced fact: malformed ci-workflow claim")); continue; }
            var srcName = ciDefined
                ? (Prop(f, "workflowPath") ?? Prop(f, "projectPath") ?? f.Evidence?.FilePath ?? "") // the workflow IS the source; projectPath may be absent by the reviewed disposition
                : (Prop(f, "projectPath") ?? f.Evidence?.FilePath ?? "");
            producedProducers.Add(new ProducerEntry { Repo = key, PackageId = pkg!, ProducedVersion = string.IsNullOrEmpty(pv) ? null : pv, EvidenceNote = $"tracemap PackageProduced ({srcName})", Provenance = ciDefined ? "ci-defined" : "project-declared" }); // SPEC-020 §2: recorded at fusion, never reconstructed
            // dependency-graph v0 §13A: the same claim BEFORE fusion, with the producer structure the
            // collapsed entry cannot hold (project, workflow, identity tiers, pack-dependency evidence).
            // The claim is fused into the entry above either way; a malformed value drops only this row.
            if (!TryProducerClaim(f, key, pkg!, pv, ciDefined, out var claimRow, out var claimWhy))
            {
                ingestGaps.Add($"skipped producer claim for PackageProduced fact {f.FactId} in {key}: {claimWhy} — {Esc(pkg!)} (the producer entry is unaffected; only its pre-fusion row is dropped)");
            }
            else producerClaims.Add(claimRow!);
        }
        // file order: a function of identity and claim shape, never of fact order — and TOTAL: every
        // row survives (nothing is deduped away as the fused entries are), so the raw repo spelling
        // breaks the last tie between spellings that normalize alike (R-dup and R-dup/)
        int ClaimRank(ProducerClaim c) => c.ClaimProvenance == "ci-defined" ? 0 : 1;
        producerClaims = producerClaims
            .OrderBy(c => NormBasic(c.Repo), StringComparer.Ordinal).ThenBy(c => c.PackageId, StringComparer.Ordinal).ThenBy(ClaimRank)
            .ThenBy(c => c.ProjectPath ?? "", StringComparer.Ordinal).ThenBy(c => c.WorkflowPath ?? "", StringComparer.Ordinal)
            .ThenBy(c => c.ExtractorVersion ?? "", StringComparer.Ordinal).ThenBy(c => c.Version ?? "", StringComparer.Ordinal)
            .ThenBy(c => c.Repo, StringComparer.Ordinal).ToList();

        // PR5 Baz round 2: scan-vs-scan duplicates are NOT sidecar overrides — dedup BEFORE the merge so
        // every duplicate the merge loop sees is genuinely cross-source. Identical declarations collapse
        // silently (idempotent, case-insensitive — NuGet ids); one package at TWO versions inside the
        // scan is an honest warning (evidenced beats unevidenced, then ordinal — fact order never decides).
        // SPEC-020 §2b (tracemap #851): provenance PRECEDES version in the ordering — precedence is
        // operator > ci > project, so a ci-workflow claim of a package beats a project-declared claim of
        // the SAME package even at the same version (the loser is noted, never silently dropped); two
        // versions inside ONE source remain the scan contradicting itself.
        var dedupedScan = new List<ProducerEntry>();
        var conventionPrecedenceCount = 0; // the parallel-claims norm: both claims versionless, ci wins the class rank (2026-11-10 — counted, not warned: the wall was the noise)
        foreach (var g in producedProducers.GroupBy(p => (NormBasic(p.Repo), p.PackageId.ToLowerInvariant())))
        {
            int ProvRank(string? prov) => prov switch { "ci-defined" => 0, _ => 1 }; // ci-defined first AMONG CONFLICTS (equal evidence)
            // PR7 Baz r6: EVIDENCE outranks class — a versionless claim conflicts with nothing, so a
            // concrete lower-class version must not be dropped from planning (VersionGroups) by an
            // unevidenced higher-class claim; class breaks ties among equally-evidenced claims.
            var ordered = g.OrderBy(p => Ord(p.ProducedVersion) == "" ? 1 : 0)
                           .ThenBy(p => ProvRank(p.Provenance))
                           .ThenBy(p => Ord(p.ProducedVersion), StringComparer.Ordinal)
                           .ThenBy(p => p.PackageId, StringComparer.Ordinal)
                           .ThenBy(p => Ord(p.EvidenceNote), StringComparer.Ordinal)
                           .ThenBy(p => p.Repo, StringComparer.Ordinal).ToList();
            var winner = ordered[0];
            // SPEC-020 §2: cross-source precedence notes the loser (both provenances named) — once per
            // DISTINCT losing (provenance, version) claim; identical duplicate facts never flood stderr (PR7 Codex r1)
            foreach (var loser in ordered.Where(p => p != winner && p.Provenance != winner.Provenance)
                                         .GroupBy(p => (p.Provenance, p.ProducedVersion)).Select(grp => grp.First()))
            {
                // three shapes: the class conflict (ci over project at equal evidence — the SPEC-020 §2
                // rule); the evidence inversion (a versionless ci claim cannot drop a concrete project
                // version — precedence resolves CONFLICTS, and a versionless claim conflicts with
                // nothing); and the mirrored versionless-project loser under a versioned ci winner
                var why = loser.ProducedVersion is null && ProvRank(loser.Provenance) < ProvRank(winner.Provenance)
                    ? "evidence beats unevidence — the losing ci-workflow claim carries no version (not a conflict); operator sidecar still wins at merge"
                    : loser.ProducedVersion is null && ProvRank(loser.Provenance) > ProvRank(winner.Provenance)
                        ? "the losing project claim carries no version (not a conflict)"
                        : "operator sidecar still wins over both at merge (SPEC-020 §2)";
                if (loser.ProducedVersion is null && ProvRank(loser.Provenance) > ProvRank(winner.Provenance))
                {
                    // the parallel-claims NORM (2026-11-10): every hinted repo's package carries both
                    // claims, ci wins the class rank — warning each one was a wall of the expected
                    // outcome (live: Joe's ingest log). Counted once below; the genuinely notable
                    // shapes (the inversion, operator wins) stay loud per-package.
                    conventionPrecedenceCount++;
                    continue;
                }
                Console.Error.WriteLine($"warning: producer precedence for {Esc(NormBasic(winner.Repo))}/{Esc(winner.PackageId)} — {Esc(winner.Provenance!)} '{Esc(winner.ProducedVersion ?? "unevidenced")}' kept over {Esc(loser.Provenance!)} '{Esc(loser.ProducedVersion ?? "unevidenced")}'; {why}");
            }
            // the self-contradiction check runs PER SOURCE CLASS (PR7 Codex r1): a losing provenance that is
            // internally inconsistent (two versions inside project-declared, say) still gets its honest
            // diagnostic — precedence resolving the classes must not silence a class contradicting itself
            foreach (var byProv in g.GroupBy(p => p.Provenance ?? ""))
            {
                // bounded rendering (PR7 Baz r2 + Codex r4, ACTUALLY LANDED THIS TIME — the round-3
                // commit claimed this cap but shipped only the Program.cs half): distinct tracking is
                // CAPPED at 64 — no unbounded internal set, no fabricated exact count past the cap
                // deterministic + bounded (PR7 Baz r6): sort the class's version strings ONCE (references
                // to already-materialized input — no new memory), walk the distinct run, cap at 64; the
                // shown five are the TRUE ordinal-first regardless of fact order, and the cap point is fixed
                const int claimCap = 64;
                var seen = new HashSet<string?>();
                var overflowed = false;
                var top = new List<string?>();
                foreach (var v in byProv.Select(p => p.ProducedVersion).OrderBy(v2 => Ord(v2), StringComparer.Ordinal))
                {
                    if (!seen.Add(v)) continue; // duplicates prove nothing new; only the honest 65th DISTINCT value overflows (PR7 Codex r5)
                    if (seen.Count > claimCap) { overflowed = true; break; }
                    if (top.Count < 5) top.Add(v); // the stream is ordinal-sorted — the first 5 distinct ARE the smallest
                }
                var total = seen.Count;
                if (total <= 1 && !overflowed) continue;
                var totalText = overflowed ? $"{claimCap}+" : $"{total}";
                var shown = top.Select(v => $"'{Esc(Ord(v) == "" ? "unevidenced" : v!)}'").ToList();
                if (overflowed) shown.Add("(+more)"); else if (total > shown.Count) shown.Add($"(+{total - shown.Count} more)");
                var classWinner = ordered.First(p => p.Provenance == byProv.Key); // the class's own ordinal-ordered pick
                Console.Error.WriteLine($"warning: scan declares '{Esc(winner.Repo)}/{Esc(winner.PackageId)}' at {totalText} versions ({string.Join(", ", shown)}) within {Esc(byProv.Key)} claims — '{Esc(Ord(classWinner.ProducedVersion) == "" ? "unevidenced" : classWinner.ProducedVersion!)}' kept; the scan contradicts itself (a human resolves)");
            }
            dedupedScan.Add(winner);
            // PR7 Codex r7: a VERSIONLESS claim of another provenance class conflicts with nothing —
            // it persists ALONGSIDE the versioned winner (both recorded), so the ci source's existence
            // survives into the registry's ciDefined count instead of reading as absent. Conflicting
            // (versioned) losers are still dropped with their warning; the one-entry-per-package model
            // holds exactly where versions actually conflict.
            // PR7 Codex r7 + the 2026-11-09 live seam: the shadow exists to keep the HIGHER-class
            // source visible when it lost on EVIDENCE (a versioned project claim beating a versionless
            // ci claim — the registry must not read the ci source as absent). A LOWER-class versionless
            // loser adds nothing — the winner already dominates it by class — and surfacing it as a
            // second boundary row misrepresented the outcome (the package read as BOTH ci-defined AND
            // project-declared; live estate finding, DoorCodes).
            foreach (var shadow in g.Where(p => p != winner && p.Provenance != winner.Provenance && Ord(p.ProducedVersion) == ""
                                                && ProvRank(p.Provenance) < ProvRank(winner.Provenance))
                                    .GroupBy(p => p.Provenance).Select(grp => grp.First()))
                // PR7 Codex r8: the shadow adopts the WINNER's identity spelling — the group is one
                // package (case-folded), and a variant-spelled shadow would trip the loader's own
                // SPEC-021 same-sidecar rejection; the shadow's provenance + versionless-ness is the claim
                dedupedScan.Add(new ProducerEntry { Repo = winner.Repo, PackageId = winner.PackageId, ProducedVersion = null, EvidenceNote = shadow.EvidenceNote, Provenance = shadow.Provenance });
        }
        producedProducers = dedupedScan;
        if (conventionPrecedenceCount > 0)
            Console.Error.WriteLine($"note: {conventionPrecedenceCount} package(s) resolved ci-defined over project-declared per class precedence (both claims versionless — the parallel-claims norm; no information lost, the losers are absorbed)");

        if (multiDirMissing.Count > 0 || !producerSatisfiedByScan)
        {
            var missing2 = new List<string>(multiDirMissing);
            if (!producerSatisfiedByScan && producedProducers.Count == 0) missing2.Insert(0, "--producer"); // B1(b): PackageProduced facts satisfy the producer side
            if (missing2.Count > 0)
            {
                var hint = missing2.Contains("--producer") ? "" : " (--producer satisfied by PackageProduced facts)";
                var dirList = string.Join(", ", scanDirs.Take(3).Select(Path.GetFileName)) + (scanDirs.Length > 3 ? $" (+{scanDirs.Length - 3} more)" : ""); // never a 130-name wall
                Console.Error.WriteLine($"error: {scanDirs.Length} scan dirs in this run ({dirList}) — sidecars are run-wide: pass {string.Join(" ", missing2)} explicitly (auto-discovery is single-dir only){hint}");
                return 1;
            }
        }


        // ---- atomic output: temp dir as SIBLING of outDir (same volume, so Directory.Move works);
        //      safe swap = move old aside, move new in, delete old; rollback on failure ----
        var outParent = Path.GetDirectoryName(Path.GetFullPath(outDir)) ?? ".";
        var outName = Path.GetFileName(Path.GetFullPath(outDir));
        var tempDir = Path.Combine(outParent, "." + outName + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        var inputDir = Path.Combine(tempDir, "input");
        try
        {
        Directory.CreateDirectory(inputDir);

        // Ingest gaps reach the plan (B4): attach to the RIGHT repo's coverage, before writing
        // R3-2: store as (repoKey, message) at creation time; attach by exact key.
        // Estate-wide gaps (missing sidecar) attach to every repo deliberately.
        foreach (var cov in coverage)
        {
            cov.Gaps.AddRange(repoIngestGaps.Where(g => g.Key == cov.Repo).Select(g => g.Value));
            cov.Gaps.AddRange(estateIngestGaps);
            if (cov.Gaps.Count > 0) cov.Status = "gaps";
        }
        foreach (var g in ingestGaps) Console.Error.WriteLine($"warning: {g}");

        // Package evidence
        var pkgEvidence = new PackageEvidence
        {
            SchemaVersion = "package-evidence.v0", Source = "tracemap-ingest",
            Facts = evidence.Values.SelectMany(v => v).ToList(), ScanCoverage = coverage,
        };
        // pinned newline (ReplaceLineEndings): newer .NET runtimes emit \r\n for indented JSON on
        // Windows — artifact bytes must not float with the host runtime (same class as StableJsonEncoder)
        File.WriteAllText(Path.Combine(inputDir, "package-evidence.v0.json"), JsonSerializer.Serialize(pkgEvidence, WriteOpts).ReplaceLineEndings("\n"));

        var freshnessPath = Path.Combine(inputDir, "build-freshness.v0.json");
        var freshnessEntries = verifiedBuilds.Select(kv => new BuildFreshnessEntry
            { Repo = kv.Key, Freshness = kv.Value ? "fresh-by-build" : "stale" }).ToList();
        if (freshnessEntries.Count > 0)
            File.WriteAllText(freshnessPath, JsonSerializer.Serialize(
                new BuildFreshnessFile { SchemaVersion = "build-freshness.v0", Repos = freshnessEntries }, WriteOpts).ReplaceLineEndings("\n"));
        else if (File.Exists(freshnessPath)) File.Delete(freshnessPath);

        // Lockfile rows — SPEC-008: one v2 file for ALL repos with lockfile facts (repos sorted by name);
        // no lockfile file at all when there are none (unchanged for lockfile-less scans)
        if (lockfiles.Count > 0)
        {
            var v2 = new LockfileRowsV2
            {
                SchemaVersion = "lockfile-rows.v2",
                Repos = lockfiles.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => new LockfileRepo { Repo = kv.Key, Rows = kv.Value }).ToList(),
            };
            File.WriteAllText(Path.Combine(inputDir, "lockfile-rows.v2.json"), JsonSerializer.Serialize(v2, WriteOpts).ReplaceLineEndings("\n"));
        }

        // the repo-frameworks channel: written beside the lockfile channel, same conditional shape
        if (repoFrameworks.Count > 0)
        {
            File.WriteAllText(Path.Combine(inputDir, "repo-frameworks.v0.json"), JsonSerializer.Serialize(
                new RepoFrameworksFile
                {
                    Repos = repoFrameworks.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => new RepoFrameworksRepo { Repo = kv.Key, Tfms = kv.Value.OrderBy(t => t, StringComparer.Ordinal).ToList() }).ToList(),
                }, WriteOpts).ReplaceLineEndings("\n"));
        }

        // the repo-structure channel (dependency-graph v0 §13B): written only when a scan evidenced a
        // project or a solution — same conditional shape as the channels above it
        if (structure.Count > 0)
        {
            File.WriteAllText(Path.Combine(inputDir, "repo-structure.v0.json"), JsonSerializer.Serialize(
                new RepoStructureFile
                {
                    Repos = structure.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => new RepoStructureRepo
                        {
                            Repo = kv.Key,
                            Solutions = kv.Value.Solutions.ToList(),
                            Projects = kv.Value.Projects.Select(p => new RepoStructureProject { Path = p.Key, Tfms = p.Value.OrderBy(t => t, StringComparer.Ordinal).ToList() }).ToList(),
                        }).ToList(),
                }, WriteOpts).ReplaceLineEndings("\n"));
        }

        // Sidecars (validated)
        var producerSource = producerPath ?? (scanDirs.Length == 1 ? FindSidecar(scanDirs, "producer-evidence.v0.json") : null); // multi-dir: never auto-discover (SPEC-011 §3) — scan-discovered producers + explicit flag are the only sources
        var pResult = CopyValidatedProducer(producerSource,
            Path.Combine(inputDir, "producer-evidence.v0.json"), "producer-evidence.v0", ingestGaps, producedProducers, producerClaims);
        if (pResult != 0) return pResult;
        var oResult = CopyValidated(ownershipPath ?? FindSidecar(scanDirs, "ownership.v0.json"),
            Path.Combine(inputDir, "ownership.v0.json"), "ownership.v0", ingestGaps);
        if (oResult != 0) return oResult;
        if (hasDelta) File.Copy(deltaFile, Path.Combine(inputDir, "delta.json"), true);
        if (scopePath is not null)
        {
            // SPEC-017 said "the flag's bytes win" — but a plain-list flag's bytes are NOT loadable
            // (Scope.ParseAndValidate is JSON-only). The CANONICAL normalization wins: same schema,
            // same include list, loadable by every consumer (review: ingest succeeded, plan failed).
            File.WriteAllText(Path.Combine(inputDir, "scope.v0.json"), canonicalScopeText is { } canonical
                ? canonical + (canonical.EndsWith("\n") ? "" : "\n")
                : File.ReadAllText(scopePath));
        }
        if (archivedPath is not null)
        {
            // tolerant carrier (the scope plain-list precedent): a JSON sidecar copies verbatim; a plain
            // one-name-per-line list (the scan-estate --archived shape) is wrapped into archived.v0.json
            var text = File.ReadAllText(archivedPath).TrimStart('\uFEFF'); // one legal BOM (PowerShell default write); JSON sniff and line parsing both choke on it
            if (text.TrimStart().StartsWith('{'))
                File.Copy(archivedPath, Path.Combine(inputDir, "archived.v0.json"), true);
            else
            {
                var names = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
                File.WriteAllText(Path.Combine(inputDir, "archived.v0.json"),
                    JsonSerializer.Serialize(new ArchivedFile { Repos = names }, WriteOpts).ReplaceLineEndings("\n") + "\n");
            }
        } // archived annotation rides the fixture input (planner excludes from waves)



        }
        catch
        {
            FsSwap.TryDeleteDirQuiet(tempDir);
            throw;
        }

        // Safe swap: move old aside, move new in, delete old (rollback on failure)
        var backupDir = Path.Combine(outParent, "." + outName + ".old-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (Directory.Exists(outDir)) FsSwap.MoveDir(outDir, backupDir);
            try { FsSwap.MoveDir(tempDir, outDir); }
            catch { FsSwap.RollbackMove(backupDir, outDir); throw; }
            FsSwap.TryDeleteDirQuiet(backupDir); // installed — old-output cleanup is never fatal
        }
        finally { FsSwap.TryDeleteDirQuiet(tempDir); }
        Console.Error.WriteLine($"ingested: {evidence.Values.Sum(v => v.Count)} consumer facts, {lockfiles.Values.Sum(v => v.Count)} lockfile rows, {repoKeys.Count} repos → {outDir}");
        return 0;
    }

    // SPEC-017: scan-estate's atomic-swap siblings (.name.tmp-xxxxxxxx / .name.old-xxxxxxxx — 8 hex).
    // Deliberately NARROW: the rule exists to hide swap leftovers, not to redefine which children are
    // scans — a dot-named child with facts.ndjson is still a scan per SPEC-011 (PR #2 Baz round 1).
    // Each marker is tested INDEPENDENTLY: a repo named foo.tmp-copy leaves .foo.tmp-copy.old-deadbeef,
    // and stopping at the embedded .tmp- would miss the real .old- suffix (PR #2 Codex P2).
    internal static bool IsSwapDir(string name)
    {
        if (!name.StartsWith('.')) return false;
        return MatchesSwapMarker(name, ".tmp-") || MatchesSwapMarker(name, ".old-");
        static bool MatchesSwapMarker(string name, string marker)
        {
            var idx = name.LastIndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) return false;
            var suffix = name[(idx + marker.Length)..];
            return suffix.Length == 8 && suffix.All(Uri.IsHexDigit);
        }
    }

    // repoName from a scan dir's manifest, if readable — for alternate-snapshot detection during discovery.
    static string? TryReadRepoName(string scanDir)
    {
        try
        {
            var manifestPath = Path.Combine(scanDir, "scan-manifest.json");
            if (!File.Exists(manifestPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            return doc.RootElement.TryGetProperty("repoName", out var rn) ? rn.GetString() : null;
        }
        catch { return null; }
    }

    // The directory's on-disk spelling (parent enumeration, case-insensitive probe) — canonical for dedup.
    static string CanonicalDirPath(string path)
    {
        var full = Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!Directory.Exists(full)) return full;
        var parent = Path.GetDirectoryName(full);
        var name = Path.GetFileName(full);
        if (parent is null || name.Length == 0) return full;
        var onDisk = Directory.GetDirectories(parent).FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
        return onDisk ?? full;
    }

    // SPEC-014: enumerate distinct repo keys across scan dirs exactly as ingest would see them.
    // Malformed scan data is a TYPED error (a file ingest cannot process must not quietly yield a
    // partial ownership file); a facts file with zero facts still yields the manifest's repo when
    // one exists (ingest parity), and missing files.ndjson is a typed error for explicit dirs.
    internal static (List<string> Keys, string? Error) EnumerateRepoKeysChecked(string[] scanDirs)
    {
        var keys = new SortedDictionary<string, string>(StringComparer.Ordinal); // key -> label (first seen)
        foreach (var dir in scanDirs)
        {
            var factsPath = Path.Combine(dir, "facts.ndjson");
            var manifestPath = Path.Combine(dir, "scan-manifest.json");
            TmManifest? manifest = null;
            if (File.Exists(manifestPath))
            {
                try { manifest = JsonSerializer.Deserialize<TmManifest>(File.ReadAllText(manifestPath), JsonOpts); }
                catch (JsonException ex) { return (new List<string>(), $"malformed scan-manifest.json in {dir}: {ex.Message}"); }
            }
            var sawFact = false;
            if (File.Exists(factsPath))
            {
                foreach (var line in File.ReadLines(factsPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    TmFact? f;
                    try { f = JsonSerializer.Deserialize<TmFact>(line, JsonOpts); }
                    catch (JsonException ex) { return (new List<string>(), $"malformed facts.ndjson in {dir}: {ex.Message}"); }
                    if (f is null) continue;
                    sawFact = true;
                    var key = RepoKey(f, manifest);
                    if (!keys.ContainsKey(key)) keys[key] = f.Repo ?? manifest?.RepoName ?? key;
                }
            }
            else if (!File.Exists(manifestPath))
            {
                return (new List<string>(), $"{dir} is not a scan (no facts.ndjson, no scan-manifest.json)");
            }
            else
            {
                return (new List<string>(), $"{dir} has scan-manifest.json but no facts.ndjson — ingest rejects it as an incomplete scan"); // explicit dirs: no silent manifest fallback (discovery already warns+skips)
            }
            if (!sawFact && manifest?.RepoName is { } rn) // zero-facts scan: ingest still registers the repo
            {
                var key = RepoKey(new TmFact { Repo = rn }, manifest);
                if (!keys.ContainsKey(key)) keys[key] = rn;
            }
        }
        return (keys.Keys.ToList(), null);
    }
    internal static List<string> EnumerateRepoKeys(string[] scanDirs) => EnumerateRepoKeysChecked(scanDirs).Keys; // legacy surface

    static string? FindSidecar(string[] dirs, string name)
    {
        foreach (var d in dirs) { var p = Path.Combine(d, name); if (File.Exists(p)) return p; }
        return null;
    }

    // A JsonElement-typed fact member as text: null/absent/JSON-null read null; a non-string value is
    // simply not text — it reads absent, exactly as it did before the member was read at all (a new
    // reader may not turn an ignored oddity into a crash).
    static string? TextEl(JsonElement? e) => e is null || e.Value.ValueKind != JsonValueKind.String ? null : e.Value.GetString();

    // ---- dependency-graph v0 §13A: the pre-fusion producer claim ----
    // Every property is read typed: upstream writes them all as strings, so the counts parse and the
    // evidence array parses out of its JSON string. A value that is present and malformed fails the
    // WHOLE row with the reason — never a partial row (a producer built on a half-read property would
    // state an evidence status the scanner never gave). Null and absent read the same: unevidenced.
    static bool TryProducerClaim(TmFact f, string key, string pkg, string? version, bool ciDefined, out ProducerClaim? claim, out string why)
    {
        claim = null; why = "";
        var props = f.Properties ?? new Dictionary<string, JsonElement>();
        (bool Ok, string? Value) Str(string name)
        {
            if (!props.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return (true, null);
            if (v.ValueKind != JsonValueKind.String) return (false, null);
            var s = v.GetString();
            return (true, string.IsNullOrEmpty(s) ? null : s);
        }
        (bool Ok, int? Value) Count(string name)
        {
            var (ok, s) = Str(name);
            if (!ok || s is null) return (ok, null);
            return int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? (true, n) : (false, null); // None: a non-negative integer, never a sign, a fraction or a blank
        }
        (bool Ok, bool? Value) Flag(string name)
        {
            if (!props.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return (true, null);
            if (v.ValueKind == JsonValueKind.True) return (true, true);
            if (v.ValueKind == JsonValueKind.False) return (true, false);
            if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b)) return (true, b);
            return (false, null);
        }
        string Bad(string name) => $"malformed value for '{name}'";

        List<PackDependencyEvidenceRow>? rows = null;
        if (props.TryGetValue("packDependencyEvidence", out var pe) && pe.ValueKind != JsonValueKind.Null)
        {
            JsonElement arr;
            if (pe.ValueKind == JsonValueKind.String) // the scanner's shape: a JSON array serialized into a string property
            {
                try { using var d = JsonDocument.Parse(pe.GetString()!); arr = d.RootElement.Clone(); }
                catch (JsonException) { why = Bad("packDependencyEvidence") + " (not JSON)"; return false; }
            }
            else arr = pe.Clone();
            if (arr.ValueKind != JsonValueKind.Array) { why = Bad("packDependencyEvidence") + " (evidence that is not an array)"; return false; }
            rows = new List<PackDependencyEvidenceRow>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) { why = Bad("packDependencyEvidence") + " (a row that is not an object)"; return false; }
                // member names are the scanner's own, matched exactly (upstream serializes a C# record)
                (bool Ok, int? Value) RowInt(string name)
                {
                    if (!el.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return (true, null);
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return (true, n);
                    if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m)) return (true, m);
                    return (false, null);
                }
                (bool Ok, string? Value) RowStr(string name)
                {
                    if (!el.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return (true, null);
                    return v.ValueKind == JsonValueKind.String ? (true, v.GetString()) : (false, null);
                }
                var (okL, line) = RowInt("Line"); var (okIh, includeHash) = RowStr("IncludeHash");
                var (okTp, targetProject) = RowStr("TargetProjectPath"); var (okPi, rowPackage) = RowStr("PackageId");
                var (okPs, rowPackageSource) = RowStr("PackageIdSource"); var (okPp, rowPackageProvenance) = RowStr("PackageIdProvenance");
                var (okTs, targetStart) = RowInt("TargetStartLine"); var (okTe, targetEnd) = RowInt("TargetEndLine");
                if (!okL || !okIh || !okTp || !okPi || !okPs || !okPp || !okTs || !okTe) { why = Bad("packDependencyEvidence") + " (a member of the wrong type)"; return false; }
                if ((line is { } l1 && l1 < 1) || (targetStart is { } s1 && s1 < 1) || (targetEnd is { } e1 && e1 < 1)) { why = Bad("packDependencyEvidence") + " (a line below 1)"; return false; }
                rows.Add(new PackDependencyEvidenceRow { Line = line, IncludeHash = includeHash, TargetProjectPath = targetProject, PackageId = rowPackage, PackageIdSource = rowPackageSource, PackageIdProvenance = rowPackageProvenance, TargetStartLine = targetStart, TargetEndLine = targetEnd });
            }
        }

        string? extractorVersion = null;
        if (f.Evidence?.ExtractorVersion is { } ev && ev.ValueKind != JsonValueKind.Null)
        {
            if (ev.ValueKind != JsonValueKind.String) { why = Bad("evidence.extractorVersion"); return false; }
            extractorVersion = ev.GetString();
            if (string.IsNullOrEmpty(extractorVersion)) extractorVersion = null;
        }
        var (okPpth, projectPath) = Str("projectPath"); if (!okPpth) { why = Bad("projectPath"); return false; }
        projectPath ??= TextEl(f.ProjectPath);
        var (okWp, workflowPath) = Str("workflowPath"); if (!okWp) { why = Bad("workflowPath"); return false; }
        var (okPip, packageIdProvenance) = Str("packageIdProvenance"); if (!okPip) { why = Bad("packageIdProvenance"); return false; }
        var (okPis, packageIdSource) = Str("packageIdSource"); if (!okPis) { why = Bad("packageIdSource"); return false; }
        var (okPsig, packSignals) = Str("packSignals"); if (!okPsig) { why = Bad("packSignals"); return false; }
        var (okPd, packDeps) = Str("packDependencies"); if (!okPd) { why = Bad("packDependencies"); return false; }
        var (okTr, truncated) = Flag("packDependenciesTruncated"); if (!okTr) { why = Bad("packDependenciesTruncated"); return false; }
        var (okLo, listOmitted) = Count("packDependenciesOmittedCount"); if (!okLo) { why = Bad("packDependenciesOmittedCount"); return false; }
        var (okDc, depCount) = Count("packDependencyCount"); if (!okDc) { why = Bad("packDependencyCount"); return false; }
        var (okDu, unresolved) = Count("packDependencyUnresolvedCount"); if (!okDu) { why = Bad("packDependencyUnresolvedCount"); return false; }
        var (okEc, evidenceCount) = Count("packDependencyEvidenceCount"); if (!okEc) { why = Bad("packDependencyEvidenceCount"); return false; }
        var (okEo, evidenceOmitted) = Count("packDependencyEvidenceOmittedCount"); if (!okEo) { why = Bad("packDependencyEvidenceOmittedCount"); return false; }
        var (okRo, referenceOmitted) = Count("packDependencyReferenceOmittedCount"); if (!okRo) { why = Bad("packDependencyReferenceOmittedCount"); return false; }
        var (okCov, coverage) = Str("packDependencyCoverage");
        if (!okCov) { why = Bad("packDependencyCoverage"); return false; }
        if (coverage is not null && coverage != "partial") { why = Bad("packDependencyCoverage") + $" (unknown value '{Esc(coverage)}')"; return false; }

        claim = new ProducerClaim
        {
            Repo = key, PackageId = pkg, ClaimProvenance = ciDefined ? "ci-defined" : "project-declared",
            Version = version, ExtractorVersion = extractorVersion,
            ProjectPath = projectPath, WorkflowPath = workflowPath,
            PackageIdProvenance = packageIdProvenance, PackageIdSource = packageIdSource, PackSignals = packSignals,
            PackDependencies = packDeps is null ? null : packDeps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            PackDependenciesTruncated = truncated, PackDependenciesOmittedCount = listOmitted,
            PackDependencyEvidence = rows,
            PackDependencyCount = depCount, PackDependencyUnresolvedCount = unresolved,
            PackDependencyEvidenceCount = evidenceCount, PackDependencyEvidenceOmittedCount = evidenceOmitted,
            PackDependencyReferenceOmittedCount = referenceOmitted,
            PackDependencyCoverage = coverage,
        };
        return true;
    }

    // SPEC-007 helpers: row identity = (lockfile, tfm, packageId); canonical order for deterministic output.
    static string Ord(string? s) => s ?? "";
    // Names is object-typed: a string on the ingest path, a JsonElement when deserialized from a file.
    // Unwrap only — never normalize: null vs "" are DISTINCT field values, and rows differing in ANY
    // field of one resolution group are a typed conflict (SPEC-007 §3).
    internal static string? NamesText(object? names) => names switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null } => null,
        JsonElement je => je.GetRawText(), // non-string payload (never emitted by ingest); compare verbatim
        _ => names.ToString(),
    };
    internal static bool SameRow(LockRow a, LockRow b) => // also used by Program's load-time validation (SPEC-007 §7)
        a.PackageId == b.PackageId // packageId is a field too: case variants share a key (compared case-insensitively) but are never identical (SPEC-007 §3)
        && Ord(a.Version) == Ord(b.Version) && Ord(a.Type) == Ord(b.Type) && Ord(a.Via) == Ord(b.Via)
        && NamesText(a.Names) == NamesText(b.Names) // no Ord(): null and "" are distinct field values (SPEC-007 §3)
        && ProvText(a.Provenance) == ProvText(b.Provenance); // SPEC-019 §4: provenance joins row identity — rows from one manifest share it by construction
    static string ProvText(RowProvenance? p) => p is null ? "" : $"{p.ManifestSha256}\0{p.Freshness}\0{p.BuildCommitSha}";
    static string DescribeRow(LockRow r) => $"{r.Type} {r.PackageId} {r.Version ?? "no-version"}";
    internal static int RowOrder(LockRow a, LockRow b) =>
        string.CompareOrdinal(Ord(a.PackageId) + "\0" + Ord(a.Lockfile) + "\0" + Ord(a.Tfm) + "\0" + Ord(a.Version),
                               Ord(b.PackageId) + "\0" + Ord(b.Lockfile) + "\0" + Ord(b.Tfm) + "\0" + Ord(b.Version));

    // Untrusted values (sidecar fields) reach diagnostics verbatim; control characters would
    // forge terminal/log line structure the redactor does not escape (house rule, PR #3 Baz round 1).
    static string Esc(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
            sb.Append(c < 0x20 || c == 0x7f ? $"\\u{(int)c:x4}" : c);
        return sb.ToString();
    }

    // SPEC-020 §2: pre-spec entries carry no provenance field — the in-band EvidenceNote marker the
    // scan-append path writes is the fallback classifier. Anything else in the sidecar is operator truth.
    internal static string MarkerProvenance(ProducerEntry p)
        => p.EvidenceNote is not null
           && p.EvidenceNote.StartsWith("tracemap PackageProduced (", StringComparison.Ordinal)
           && p.EvidenceNote.EndsWith(")", StringComparison.Ordinal)
            ? "project-declared" : "operator-declared";

    // CopyValidated + scan-produced producer merge: sidecar wins on (repo, package); scan entries
    // append (ordinal by repo then package). Emitting is deterministic.
    static int CopyValidatedProducer(string? src, string dst, string schemaVersion, List<string> gaps, List<ProducerEntry> produced, List<ProducerClaim> claims)
    {
        var rc = CopyValidated(src, dst, schemaVersion, gaps);
        if (rc != 0) return rc;
        ProducerEvidence existing;
        try { existing = JsonSerializer.Deserialize<ProducerEvidence>(File.ReadAllText(dst), JsonOpts) ?? new ProducerEvidence(); }
        catch (JsonException) { return rc; } // placeholder written by CopyValidated — parseable by construction
        existing.Producers ??= new List<ProducerEntry>();
        // dependency-graph v0 §13A: this run's scan claims ride beside the fused entries — they
        // describe THIS run, so they replace any claims[] the sidecar carried from an earlier one
        // (the entries themselves are preserved verbatim, as always). No scan claim ⇒ the key stays
        // absent and every hand-written fixture keeps its bytes.
        if (claims.Count > 0) existing.Claims = claims;
        // SPEC-020 §2: provenance recorded ONCE, here — EVERY entry the fused file carries gets the
        // stamp (sidecar ⇒ operator unless the in-band marker says scan-appended; an explicitly
        // recorded value wins). Stamping runs even when the scans found no producers, so only
        // genuinely pre-spec files ever reach the registry's marker fallback.
        var stamped = false;
        foreach (var p in existing.Producers)
            if (p.Provenance is null) { p.Provenance = MarkerProvenance(p); stamped = true; }
        if (produced.Count == 0)
        {
            if (stamped) File.WriteAllText(dst, JsonSerializer.Serialize(existing, WriteOpts).ReplaceLineEndings("\n"));
            return 0;
        }
        // NuGet ids are case-insensitive: repo key ordinal, package id ignore-case
        var byKey = existing.Producers
            .GroupBy(p => (NormBasic(p.Repo), p.PackageId.ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.First());
        // case-variant repo spellings (same ignore-case form) merge with a warning — planner identity is exact, so the human resolves
        var added = 0;
        foreach (var p in produced.OrderBy(p => NormBasic(p.Repo), StringComparer.Ordinal).ThenBy(p => p.PackageId, StringComparer.Ordinal))
        {
            var k = (NormBasic(p.Repo), p.PackageId.ToLowerInvariant());
            if (byKey.TryGetValue(k, out var dup))
            {
                // pre-deduped scan keys ⇒ every hit here IS a sidecar entry — the cross-source
                // override case; every duplicate notes the loser (same-version and unevidenced
                // included, SPEC-020 §2: the losing provenance is never silently dropped)
                Console.Error.WriteLine($"warning: producer conflict for {Esc(k.Item1)}/{Esc(p.PackageId)} — sidecar '{Esc(dup.ProducedVersion ?? "unevidenced")}' ({Esc(dup.Provenance ?? MarkerProvenance(dup))}) vs scan '{Esc(p.ProducedVersion ?? "unevidenced")}' ({Esc(p.Provenance ?? "project-declared")}); sidecar kept (scan evidence is declaration-only)");
                continue;
            }
            var caseVariantEntry = existing.Producers.FirstOrDefault(x2 => string.Equals(NormBasic(x2.Repo), k.Item1, StringComparison.OrdinalIgnoreCase) && string.Equals(x2.PackageId, p.PackageId, StringComparison.OrdinalIgnoreCase));
            if (caseVariantEntry is not null)
            { Console.Error.WriteLine($"warning: scan producer '{Esc(k.Item1)}/{Esc(p.PackageId)}' differs from existing '{Esc(NormBasic(caseVariantEntry.Repo))}/{Esc(caseVariantEntry.PackageId)}' only by spelling — kept BOTH (PACKAGE identity is case-insensitive in the planner since SPEC-021, so both join the same target; same-repo variant claims are rejected at load; REPO identity stays exact)"); } // SPEC-021 §3 (N1-qualified)
            existing.Producers.Add(p);
            // no byKey insert: scan keys are distinct by pre-dedup — the map stays sidecar-only,
            // so a duplicate hit can only mean a genuine cross-source override
            added++;
        }
        if (existing.Source == "empty") existing.Source = "tracemap-ingest"; // a placeholder became real
        File.WriteAllText(dst, JsonSerializer.Serialize(existing, WriteOpts).ReplaceLineEndings("\n"));
        if (added > 0) Console.Error.WriteLine($"note: {added} producer(s) from PackageProduced facts merged into producer-evidence.v0 (sidecar entries preserved; scan evidence is declaration-only — publicationStatus unknown)");
        return 0;
    }

    static int CopyValidated(string? src, string dst, string schemaVersion, List<string> gaps)
    {
        if (src is not null && File.Exists(src))
        {
            var content = File.ReadAllText(src);
            try
            {
                var doc = JsonDocument.Parse(content);
                if (!doc.RootElement.TryGetProperty("schemaVersion", out var sv) || sv.GetString() != schemaVersion)
                {
                    Console.Error.WriteLine($"error: sidecar {Path.GetFileName(src)}: schemaVersion mismatch — expected '{schemaVersion}', got '{(doc.RootElement.TryGetProperty("schemaVersion", out var sv2) ? sv2.GetString() : "missing")}'");
                    return 5;
                }
            }
            catch (JsonException)
            {
                Console.Error.WriteLine($"error: sidecar {Path.GetFileName(src)}: invalid JSON");
                return 5;
            }
            File.Copy(src, dst, true);
            return 0;
        }
        else
        {
            File.WriteAllText(dst, schemaVersion.Contains("producer")
                ? "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"empty\",\"producers\":[]}"
                : "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"__unset__\",\"ownerships\":[]}");
            gaps.Add($"no {schemaVersion} sidecar found; emitted empty placeholder (ownership will be unknown for all repos)");
        }
        return 0;
    }

    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    // pinned escaping (StableJsonEncoder): ingest artifacts are byte-compared against goldens
    // and feed campaign inputSha256 — output must not float with the host runtime's default table
    static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = StableJsonEncoder.Instance };
}
