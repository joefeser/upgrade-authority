using System.Text;

namespace UpgradeAuthority;

// SPEC-009: ua apply v1 — dry-run edit generation. Derives evidence-gated edit sites from a plan's
// facts (never invents), applies the upgrade-only policy, emits the canonical apply.v1 manifest and,
// with --repo, verifies each site against the checkout before emitting per-wave unified diffs.
// Read-only: no git, no branches, no PRs, no network (SPEC-010).
// A site is an edit only when a checkout bound to the evidence establishes it (docs/contracts/
// ua-dependency-graph-v0.md §24); without one every candidate site is advisory (§26). One function
// answers every consumer of edit derivation — ua apply, ua update, ua push and the task packet:
// DecideSites, below.
public static class Apply
{
    public const int RefusalExit = 6;

    // Resolved-identity comparison follows FILESYSTEM semantics (PR6 Codex r13): a case-insensitive
    // Windows checkout makes src/App.csproj and SRC/APP.CSPROJ one file — the alias fold must agree.
    static readonly StringComparer FsIdentity = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // ---- manifest model (apply.v1) ----
    public sealed class ApplyManifest { public string SchemaVersion = "apply.v1"; public ApplyDelta Delta = new(); public List<ApplyWave> Waves = new(); internal readonly List<string> Refusals = new(); } // Refusals: each is printed as `error: <line>` and refuses the run — a site the checkout could not vouch for or the site verifier refused. Never an edit (not serialized)
    public sealed class ApplyDelta { public string PackageName = "", Ecosystem = "", ChangeType = "", OldVersion = "", NewVersion = ""; }
    public sealed class ApplyWave { public int Index; public string Status = ""; public List<string> Prerequisites = new(); public string? Condition; public string? BlockedOn; public List<ApplyUnit> Units = new(); }
    public sealed class ApplyUnit { public string Repo = ""; public string Action = ""; public List<ApplyEdit>? Edits; public string? Note; }
    public sealed class ApplyEdit { public string Kind = "", Path = "", Attribute = "", OldVersion = "", NewVersion = ""; public int Line; public int? EndLine; public string EvidenceKind = ""; public bool Shared; public string PackageId = ""; internal string ConstraintSource = ""; } // PackageId: the SITE's evidenced spelling (SPEC-021 §2(d)) — emitted only when it differs from delta.packageName; ConstraintSource: the row's own, for ua update's report

    public static int Run(string fixtureDir, string? repoDir, string? outDir)
    {
        var engine = Program.LoadEngine(fixtureDir);
        var plan = engine.BuildPlan();
        // The checkout is bound to the repository and the revision the evidence describes BEFORE anything in
        // it is read. One that cannot be bound yields no actionable edit: its sites are named and left alone.
        BoundCheckout? checkout = null;
        string? unbound = null;
        if (repoDir is not null) (checkout, unbound) = CheckoutBinding.Bind(repoDir, origin => engine.RepoOfOrigin(origin), name => engine.RepoNamed(name), repo => engine.EvidenceRevision(repo));
        var manifest = BuildManifest(engine, plan, checkout, unbound);
        if (unbound is not null)
        {
            var advisory = manifest.Waves.SelectMany(w => w.Units).Where(u => u.Note is not null).Select(u => $"{u.Repo}: {u.Note}").ToList();
            Console.Error.WriteLine($"error: checkout not verified — {unbound}; no edit is derived" + (advisory.Count > 0 ? "\n  " + string.Join("\n  ", advisory) : ""));
            return RefusalExit;
        }
        // a site the reader could not vouch for, or the site verifier refused, is a typed refusal like any
        // other stale evidence: it never becomes an edit, and the run does not read as a clean "nothing to do"
        foreach (var refusal in manifest.Refusals) Console.Error.WriteLine($"error: {refusal}");
        if (manifest.Refusals.Count > 0) return RefusalExit;

        if (outDir is null)
        {
            Console.Write(WriteManifest(manifest));
            return 0;
        }

        if (repoDir is not null)
        {
            // --repo maps ONE repo checkout (SPEC-009 §5): a manifest with edits in more than one repo
            // cannot be verified against a single --repo — refuse rather than mix checkouts (PR14 Q6).
            var editedRepos = manifest.Waves.SelectMany(w => w.Units).Where(u => u.Edits is { Count: > 0 }).Select(u => u.Repo).Distinct().ToList();
            if (editedRepos.Count > 1)
            {
                Console.Error.WriteLine($"error: manifest carries edits for {editedRepos.Count} repos ({string.Join(", ", editedRepos)}) — --repo maps ONE checkout; run apply per-repo (v1: per-repo fixtures are the estate path)");
                return 1;
            }
        }

        // Output is atomic (house rule): EVERYTHING lands in a sibling temp dir and swaps in only on
        // success, so a refusal never leaves partial patches or a half-written dir behind (PR14 Q5).
        var outParent = Path.GetDirectoryName(Path.GetFullPath(outDir)) ?? ".";
        var outName = Path.GetFileName(Path.GetFullPath(outDir));
        var realOutDir = outDir;
        outDir = Path.Combine(outParent, "." + outName + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "apply.v1.json"), WriteManifest(manifest));

            if (repoDir is not null)
            {
                var rcPatches = WriteVerifiedPatches(manifest, checkout, outDir);
                if (rcPatches != 0) return rcPatches;
            }

            // safe swap: move old aside, move new in, delete old; rollback on failure
            var backupDir = Path.Combine(outParent, "." + outName + ".old-" + Guid.NewGuid().ToString("N")[..8]);
            if (Directory.Exists(realOutDir)) FsSwap.MoveDir(realOutDir, backupDir);
            try { FsSwap.MoveDir(outDir, realOutDir); }
            catch { FsSwap.RollbackMove(backupDir, realOutDir); throw; }
            FsSwap.TryDeleteDirQuiet(backupDir); // installed — old-output cleanup is never fatal
        }
        finally { FsSwap.TryDeleteDirQuiet(outDir); }

        Console.Error.WriteLine($"apply: {manifest.Waves.Sum(w => w.Units.Sum(u => u.Edits?.Count ?? 0))} verified edit(s) across {manifest.Waves.Count} wave(s) -> {realOutDir}");
        return 0;
    }

    // ---- edit derivation (SPEC-009 §3) ----
    static string SiteOf(Fact f) => $"{f.Path}:{f.Line?.ToString() ?? "?"} {(f.DeclaredConstraint.Length > 0 ? f.DeclaredConstraint : "-")}";


    // `checkout`: a checkout bound for ONE repository, or null when the run verified none. `unbound`: why —
    // the binding's own reason, or that no checkout was given.
    internal static ApplyManifest BuildManifest(Engine engine, Plan plan, BoundCheckout? checkout = null, string? unbound = null) // also used in Push (SPEC-010) and the task packet
    {
        if (unbound is null) unbound = checkout is null ? NoCheckoutGiven : null;
        var target = plan.Delta.PackageName;
        var m = new ApplyManifest
        {
            Delta = new ApplyDelta { PackageName = target, Ecosystem = plan.Delta.Ecosystem, ChangeType = plan.Delta.ChangeType, OldVersion = plan.Delta.OldVersion, NewVersion = plan.Delta.NewVersion },
        };
        var planRepo = plan.Repos.ToDictionary(r => r.Repo, StringComparer.Ordinal);
        foreach (var w in plan.Waves)
        {
            var aw = new ApplyWave { Index = w.Index, Status = w.Status, Prerequisites = w.Prerequisites.ToList(), Condition = w.Condition, BlockedOn = w.BlockedOn };
            foreach (var u in w.ReleaseUnits)
            {
                var repo = u.Repo;
                var pr = planRepo.GetValueOrDefault(repo);
                if (pr?.Ownership == "external")
                {
                    aw.Units.Add(new ApplyUnit { Repo = repo, Action = "external-request-await" }); // ownership outranks producer semantics (PR14 Q4)
                    continue;
                }
                if (engine.ProducesTarget(repo))
                {
                    aw.Units.Add(new ApplyUnit { Repo = repo, Action = "republish-required", Note = N2() });
                    continue;
                }

                // the reader belongs to ONE repository: another repository's paths never reach it, and a
                // repository whose checkout this run did not verify has no verified checkout
                var sites = DecideSites(engine, repo, target, plan.Delta.NewVersion, checkout is not null && string.Equals(repo, checkout.Repo, StringComparison.Ordinal) ? checkout : null,
                    checkout is null ? unbound : $"this run verified the checkout of {checkout.Repo}, not of {repo}", m.Refusals);
                // the operations the scan keeps for audit only are named, so a consumer that resolves the package through a
                // conditional, removed or unresolvable site is read as that — never as "transitive exposure" and never as gone.
                // A stated Update can be the site a project's version goes through while staying, as a row, no consumer
                // evidence: the note says which of the two it is.
                var auditNote = (engine.UnqualifiedView.TryGetValue(repo, out var auditRows) ? auditRows : []).Where(f => Engine.PkgEq(f.PackageId, target) && f.Operation is not null)
                    .Select(f => $"{f.Path}:{f.Line?.ToString() ?? "?"} {f.Operation} ({f.OperationReason ?? "unqualified"}{(sites.Owners.Any(o => o.Path == f.Path && o.Line == f.Line && o.ConstraintSource == f.ConstraintSource) ? $"; version site for {f.Projects.FirstOrDefault() ?? f.Path}" : "")})").Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } audit ? "audit only, never consumer evidence: " + string.Join("; ", audit) : null;
                var keptNote = sites.Kept.Count == 0 ? null : "not edited: " + string.Join("; ", sites.Kept.Distinct(StringComparer.Ordinal));
                // every candidate site refused: the refusal IS the diagnosis — a constraint template would misname it
                string? With(string? template) => string.Join(" | ", new[] { template, keptNote, auditNote, sites.Refused.Count == 0 || sites.AllRefused ? null : "no edit: " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal)) }.Where(x => x is not null));
                if (sites.Advisory is not null)
                {
                    aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With(sites.Advisory) });
                    continue;
                }
                if (sites.Edits.Count == 0 && sites.AllRefused && sites.HighestSatisfied is null)
                {
                    aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With("no edit for " + target + " in " + repo + ": every candidate site is " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal))) });
                    continue;
                }

                if (sites.Edits.Count > 0) aw.Units.Add(new ApplyUnit { Repo = repo, Action = "edit", Edits = sites.Edits, Note = string.Join(" | ", new[] { keptNote, auditNote }.Where(x => x is not null)) is { Length: > 0 } unitNote ? unitNote : null });
                else if (sites.HighestSatisfied is not null && sites.Unresolved == 0) aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With(N4(repo, target, sites.HighestSatisfied, plan.Delta.NewVersion)) }); // satisfied AND every pin-bearing site evaluated — otherwise the constraint note is the honest one
                else if (sites.RowCount > 0) aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With(N3(repo, target, ConstraintKind(engine, repo, target))) });
                else aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With(N1(repo, target)) });
            }
            m.Waves.Add(aw);
        }
        return m;
    }

    internal const string NoCheckoutGiven = "no checkout was given — ua apply --repo <checkout> verifies the sites against it before any edit is derived";

    // ---- the one rule (docs/contracts/ua-dependency-graph-v0.md §26) ----
    // Which sites of `target` in `repo` are edits towards `newVersion`, for EVERY consumer of edit
    // derivation — ua apply, ua update, ua push and the task packet read this answer and nothing else.
    // A site is an edit only when all of this holds: its row is consumer evidence carrying an exact
    // version at a located line; it is the site its project's resolution goes through (VersionOwners);
    // and a checkout verified for this repository at the evidence revision establishes it AND the site
    // verifier finds exactly one occurrence of the version there. Without a verified checkout nothing is
    // an edit: every candidate site is named as advisory, with the reason there is no checkout. With
    // one, a site it does not establish is refused, with the reason. Neither is ever listed as an edit.
    internal sealed class SiteSet
    {
        public List<ApplyEdit> Edits = new();       // actionable: established and verified in the checkout
        public List<Fact> Owners = new();           // the sites each project's resolution goes through
        public List<string> Kept = new();           // versioned sites a project's resolution does not go through
        public List<string> Refused = new();       // a site the verified checkout does not establish, and why
        public string? Advisory;                    // no verified checkout for the repository: why, and the candidate sites
        public string? HighestSatisfied;            // PR6 Codex r4: an already-satisfied owner — N4 must not hide an unevaluated site
        public int Unresolved;                      // pin-bearing sites that could not be evaluated
        public bool AllRefused;                     // every versioned site of every project was refused
        public int RowCount;                        // consumer rows of the package in this repository
    }

    internal static SiteSet DecideSites(Engine engine, string repo, string target, string newVersion, BoundCheckout? checkout, string? noCheckout, List<string>? refusals = null)
        => DecideSites(engine, repo, target, newVersion, checkout, noCheckout, refusals, CompareCore);

    // `compare` is the caller's own law for "below the target" (null: not comparable): apply compares numeric
    // cores, ua update exact versions by semver. Everything else that makes a site an edit is decided here, once.
    internal static SiteSet DecideSites(Engine engine, string repo, string target, string newVersion, BoundCheckout? checkout, string? noCheckout, List<string>? refusals, Func<string, string, int?> compare)
    {
        var d = new SiteSet();
        var rows = engine.ApplyFacts(repo).Where(f => Engine.PkgEq(f.PackageId, target)).ToList(); // SPEC-021 §2(c)
        d.RowCount = rows.Count;
        var audit = engine.UnqualifiedView.TryGetValue(repo, out var auditRows) ? auditRows.Where(f => Engine.PkgEq(f.PackageId, target)).ToList() : [];
        if (checkout is null)
        {
            // No verified checkout for this repository: nothing is an edit. The sites the evidence alone puts
            // below the target are named as candidates — each is an edit only if a verified checkout establishes
            // it. A repository with no such site keeps the note its evidence earns (N1, N3, N4): there is
            // nothing a checkout could add to it.
            var candidates = rows.Concat(audit).Where(f => f.Line is not null && f.DeclaredConstraint.Length > 0 && compare(f.DeclaredConstraint, newVersion) is < 0).Select(SiteOf).Distinct(StringComparer.Ordinal).ToList();
            if (candidates.Count > 0) d.Advisory = "advisory — no verified checkout for " + repo + ", no edit is derived (" + noCheckout + ") | candidate sites: " + string.Join("; ", candidates);
            d.Unresolved = rows.Count(f => f.Line is null && IsExactPin(f.DeclaredConstraint));
            return d;
        }
        // edit ownership: one site per owning project — the one its resolution actually goes through
        var (owners, kept, unlocated, refused) = VersionOwners(engine, repo, target, rows, checkout, refusals);
        d.Owners = owners; d.Kept = kept; d.Refused = refused.List; d.AllRefused = refused.All;
        var unresolved = unlocated;
        var verifiedTexts = new Dictionary<string, (string Resolved, string Text)>(FsIdentity); // per-RESOLVED-file snapshot (PR6 r11-r13)
        foreach (var f in owners)
        {
            var (kind, attr, shared) = f.ConstraintSource switch
            {
                "Directory.Packages.props" => ("E2", "PackageVersion/Version", true),
                "VersionOverride" => ("E3", "VersionOverride", false),
                _ => f.Format == "packages.config" ? ("E4", "version", false) : ("E1", "Version", false),
            };
            var old = f.DeclaredConstraint;
            if (old.Length == 0) continue; // no local pin at this site (CPM reference inheriting the central version — expected shape, not unresolved)
            if (old.StartsWith("redacted:")) { unresolved++; continue; } // a real pin ua cannot read — N3 territory, never hidden by N4
            if (f.Line is null) { unresolved++; continue; } // unlocated: no evidenced line, no edit site — never invent a location (PR14 Q8/C3)
            var cmp = compare(old, newVersion);
            if (cmp is null) { unresolved++; continue; } // prerelease/floating — a range site could still admit the new version; N3 names it
            if (cmp >= 0) { if (d.HighestSatisfied is null || compare(old, d.HighestSatisfied) > 0) d.HighestSatisfied = old; continue; } // already-satisfied: never a downgrade
            d.Edits.Add(new ApplyEdit { Kind = kind, Path = f.Path, Attribute = attr, OldVersion = old, NewVersion = newVersion, Line = f.Line ?? 0, EndLine = f.EndLine, EvidenceKind = f.ConstraintSource == "Directory.Packages.props" ? "central-package-version.v0" : "package-evidence.v0", Shared = shared, PackageId = f.PackageId, ConstraintSource = f.ConstraintSource }); // SPEC-021 §2(d): the file's own spelling
        }
        d.Edits = d.Edits.OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ToList();
        // dedup identical (path, line, attribute, old) sites from overlapping facts
        d.Edits = d.Edits.GroupBy(e => (e.Path, e.Line, e.Attribute, e.OldVersion, e.PackageId)).Select(g => g.First()).ToList(); // SPEC-021 R2-3: the evidenced spelling joins the key — a variant element sharing the line is never silently dropped
        // an edit is verified where it is derived: exactly one occurrence of the version, in an element naming the
        // package, at the evidence line. A site the verifier refuses is not an edit; `refusals` decides what
        // that means for the run (apply and push refuse the whole run, ua update reports the site).
        var established = new List<ApplyEdit>();
        foreach (var e in d.Edits)
        {
            var (ok, err, _) = VerifySite(checkout, e, verifiedTexts);
            if (ok) { established.Add(e); continue; }
            d.Refused.Add($"{e.Path}:{e.Line} {e.OldVersion} — {err}");
            refusals?.Add(err);
        }
        d.Edits = established;
        d.Unresolved = unresolved;
        return d;
    }

    // ---- edit ownership (TraceMap #1026; the contract notice's first consumer check, item 4) ----
    // A project resolves a package through ONE site: the last operation in its evaluation that sets a version —
    // a stated Update carrying an override, a stated Update carrying a version, the reference's own override,
    // its own version, else the central pin. Every other site of that package is kept and reported, never
    // edited: an edit there changes no resolved version. A stated Update is considered only for a project that
    // holds a reference for the same package — an Update of nothing is not an edit site. `checkout` is a
    // checkout verified for `repo`: it decides the operation of a site the scan did not state, and confirms
    // the one the scan did.
    internal static (List<Fact> Owners, List<string> Kept, int Unlocated, (List<string> List, bool All) Refused) VersionOwners(Engine engine, string repo, string target, List<Fact> rows, BoundCheckout checkout, List<string>? refusals = null)
    {
        static string ProjectOf(Fact f) => f.Projects.FirstOrDefault() ?? f.Path;
        static string Site(Fact f) => $"{f.Path}:{f.Line?.ToString() ?? "?"}";
        var pin = rows.FirstOrDefault(f => f.ConstraintSource == "Directory.Packages.props");
        var references = rows.Where(f => f.ConstraintSource != "Directory.Packages.props").ToList();
        var updates = (engine.UnqualifiedView.TryGetValue(repo, out var audit) ? audit : [])
            .Where(f => Engine.PkgEq(f.PackageId, target) && f.Operation == "Update" && f.Guards is null && f.DeclaredConstraint.Length > 0 && f.Line is not null).ToList();
        var owners = new List<Fact>();
        var kept = new List<string>();
        var unlocated = 0;
        var allRefused = new List<string>();
        var projects = 0;
        var projectsRefused = 0;
        foreach (var group in references.GroupBy(ProjectOf, StringComparer.Ordinal))
        {
            var project = group.Key;
            var refs = group.OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).ToList();
            // an unlocated exact pin has no place in the order: an evidence gap (PR6 Codex r5), never a superseded site
            unlocated += refs.Count(f => f.Line is null && IsExactPin(f.DeclaredConstraint));
            var mine = updates.Where(f => string.Equals(ProjectOf(f), project, StringComparison.Ordinal)).OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).ToList();
            // a site is a version site only when the verified checkout establishes it
            var refused = new List<string>();
            bool Established(Fact f)
            {
                if (f.DeclaredConstraint.Length == 0) return true;
                if (CheckoutEstablishes(checkout, f, (p, l) => rows.Concat(updates).Any(r => string.Equals(r.Path, p, StringComparison.Ordinal) && r.Line == l)) is not (string why, var notRead)) return true;
                refused.Add($"{Site(f)} {f.DeclaredConstraint} — {why}");
                if (notRead) refusals?.Add($"stale evidence: {Site(f)} {f.DeclaredConstraint} — {why} — refused"); // a file the reader could not vouch for refuses the run
                return false;
            }
            projects += refs.Any(f => f.DeclaredConstraint.Length > 0) ? 1 : 0;
            refs.RemoveAll(f => !Established(f));
            if (refused.Count > 0 && !refs.Any(f => f.DeclaredConstraint.Length > 0)) projectsRefused++; // every versioned site this project held was refused
            Fact? owner = mine.LastOrDefault(f => f.ConstraintSource == "VersionOverride")
                ?? mine.LastOrDefault()
                ?? refs.LastOrDefault(f => f.ConstraintSource == "VersionOverride")
                ?? refs.LastOrDefault(f => f.DeclaredConstraint.Length > 0)
                ?? pin;
            if (owner is not null) owners.Add(owner);
            foreach (var f in refs.Concat(mine).Where(f => f != owner && f.Line is not null && f.DeclaredConstraint.Length > 0))
                kept.Add($"{Site(f)} {f.DeclaredConstraint} — superseded for {project} by {Site(owner!)}");
            kept.AddRange(refused);
            allRefused.AddRange(refused);
        }
        return (owners.GroupBy(f => (f.Path, f.Line, f.ConstraintSource, f.DeclaredConstraint)).Select(g => g.First()).ToList(), kept, unlocated, (allRefused, projects > 0 && projectsRefused == projects));
    }

    // A scan that does not state the operation leaves Include= and Update= indistinguishable in the evidence;
    // the checkout does not. An Include is a declaration. An Update modifies an item the project must declare
    // before it — earlier in the same project file, or in the Directory.Build.props the project imports. An
    // Update of anything else changes no resolved version. A project that imports other files is not guessed at.
    // Where the scan DOES state the operation, the checkout at the evidence revision must state the same one.
    // null: established. Otherwise (why, notRead): the site is refused; `notRead` when the checkout's reader could not vouch for the file at all
    static (string? Why, bool NotRead) CheckoutEstablishes(BoundCheckout checkout, Fact f, Func<string, int, bool> known)
    {
        if (f.Line is not int line) return (null, false);
        // every read below goes through the checkout's reader: a refused, missing or unverified file is a refusal, never a pass
        var site = checkout.Read(f.Path);
        if (!site.Read) return (site.Why == SiteText.Missing ? "the file does not exist in the checkout at the evidence revision" : "not read — " + site.Why, true);
        if (f.Format == "packages.config") return (null, false);
        var stated = line >= 1 && line <= site.Lines.Length ? OperationAt(site.Lines[line - 1], f) : null;
        if (f.Operation is not null && stated is not null && stated != f.Operation) return ($"the checkout states {stated} where the evidence states {f.Operation} — rescan", false);
        var operation = f.Operation ?? stated;
        if (operation is null) return (null, false); // neither or both at this line, and nothing stated: the site verifier decides
        if (operation == "Include")
        {
            // stale evidence: a later Update in the same file sets the version the scan holds no row for
            var lines = site.Lines;
            for (var i = line; i < lines.Length; i++)
                if (Supersedes(lines[i], f.PackageId) && !known(f.Path, i + 1)) return ($"its version is superseded in the checkout by {f.Path}:{i + 1} — a site the scan holds no row for; rescan", false);
            return (null, false);
        }
        var owner = f.Projects.FirstOrDefault();
        var isProject = owner is not null && Path.GetExtension(owner).ToLowerInvariant() is ".csproj" or ".vbproj";
        var projectRel = isProject ? owner! : f.Path;
        var project = checkout.Read(projectRel);
        if (!project.Read) return ((isProject ? $"the owning project {owner} — " : "the project file — ") + project.Why, true);
        var sameFile = string.Equals(projectRel, f.Path, StringComparison.OrdinalIgnoreCase);
        if (Declares(project.Lines, f.PackageId, sameFile ? line : int.MaxValue)) return (null, false);
        // MSBuild imports the Directory.Build.props nearest above the project and stops at the first it finds
        for (var dir = RelDir(projectRel); dir is not null; dir = dir.Length == 0 ? null : RelDir(dir))
        {
            var props = checkout.Read(dir.Length == 0 ? "Directory.Build.props" : dir + "/Directory.Build.props");
            if (!props.Read) { if (props.Why == SiteText.Missing) continue; return ($"Directory.Build.props above the project — {props.Why}", true); }
            return Declares(props.Lines, f.PackageId, int.MaxValue) ? (null, false)
                : ("Update of a package this project does not declare (no Include before it in the project file or in its Directory.Build.props)", false);
        }
        return project.Lines.Any(l => l.Contains("<Import ", StringComparison.OrdinalIgnoreCase))
            ? ("Update whose base declaration cannot be established (the project imports files ua does not follow)", false)
            : ("Update of a package this project does not declare (no Include before it in the project file and no Directory.Build.props)", false);
    }

    // the directory a repository-relative file sits in; "" is the repository root
    static string RelDir(string rel)
    {
        var i = rel.LastIndexOf('/');
        return i < 0 ? "" : rel[..i];
    }

    // the operation of the PackageReference element naming the package on this line — null when the line is none
    static string? OperationAt(string line, Fact f)
    {
        var include = line.IndexOf($"Include=\"{f.PackageId}\"", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf($"Include='{f.PackageId}'", StringComparison.OrdinalIgnoreCase) >= 0;
        var update = line.IndexOf($"Update=\"{f.PackageId}\"", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf($"Update='{f.PackageId}'", StringComparison.OrdinalIgnoreCase) >= 0;
        if (include == update) return null; // both or neither: the site verifier decides
        return include ? "Include" : "Update";
    }

    // an Update of the package on this line that sets a version
    static bool Supersedes(string line, string packageId)
        => (line.IndexOf($"Update=\"{packageId}\"", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf($"Update='{packageId}'", StringComparison.OrdinalIgnoreCase) >= 0)
           && (line.Contains("Version=", StringComparison.OrdinalIgnoreCase) || line.Contains("<Version", StringComparison.OrdinalIgnoreCase));

    // does any PackageReference on the first `beforeLine` lines Include the package (a semicolon list counts)?
    static bool Declares(string[] lines, string packageId, int beforeLine)
    {
        for (var i = 0; i < Math.Min(lines.Length, Math.Max(beforeLine - 1, 0)); i++)
        {
            var l = lines[i];
            if (!l.Contains("PackageReference", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var mark in new[] { "Include=\"", "Include='" })
            {
                for (var idx = l.IndexOf(mark, StringComparison.OrdinalIgnoreCase); idx >= 0; idx = l.IndexOf(mark, idx + mark.Length, StringComparison.OrdinalIgnoreCase))
                {
                    var end = l.IndexOf(l[idx + mark.Length - 1], idx + mark.Length);
                    if (end > idx && l[(idx + mark.Length)..end].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(id => string.Equals(id, packageId, StringComparison.OrdinalIgnoreCase))) return true;
                }
            }
        }
        return false;
    }

    static string ConstraintKind(Engine engine, string repo, string target)
    {
        var all = engine.ApplyFacts(repo).Where(f => Engine.PkgEq(f.PackageId, target)).ToList();
        var constraints = all.Select(f => f.DeclaredConstraint).ToList();
        if (constraints.All(c => c.Length == 0)) return "not-evidenced";
        if (constraints.Any(c => c.StartsWith("redacted:"))) return "redacted";
        // PR6 Codex r5: an EXACT pin without line evidence is an evidence gap, not a constraint problem —
        // diagnosing it as ranged-or-prerelease would point the operator at rewriting a valid constraint
        if (all.Any(f => f.DeclaredConstraint.Length > 0 && f.Line is null && IsExactPin(f.DeclaredConstraint)))
            return "an exact pin with no evidenced location";
        if (constraints.Any(c => c.Length == 0)) return "not-evidenced"; // mixed: at least one unconstrained site
        return "ranged-or-prerelease";
    }

    // SPEC-024: audit's usability predicate — parseable means "plain numeric pin" (the comparer's own test)
    internal static int[]? ParseCorePublic(string v) => ParseCore(v);

    // Numeric core compare: null when either side is not a plain numeric pin (prerelease etc.).
    internal static int? CompareCore(string a, string b) // shared with Planner findings (SPEC-012)
    {
        var pa = ParseCore(a); var pb = ParseCore(b);
        if (pa is null || pb is null) return null;
        for (int i = 0; i < 4; i++)
        {
            var x = i < pa.Length ? pa[i] : 0; var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }
    // SPEC-018 §4: exact-pin test extracted for sharing with drift. Same semantics as the edit-site
    // gate above (ranges/floating/prerelease/redacted fail it) with two deliberate divergences
    // stated by the spec: no line-evidence requirement and no comparison target.
    // Full semver rank, prerelease-aware: the 4-part numeric core compares first, then
    // prerelease identifiers by the semver rules (numeric identifiers compare numerically,
    // numeric < alphanumeric, a prerelease ranks BELOW the same core without one). This is
    // what the upgrade-plan layer's allowPrerelease needs — the numeric comparer cannot order
    // beta.9 vs beta.556 (ordinal puts 556 first, semantics put it last).
    internal static int CompareSemver(string a, string b)
    {
        var (coreA, preA) = SplitCorePre(a);
        var (coreB, preB) = SplitCorePre(b);
        if (coreA is null || coreB is null) return StringComparer.Ordinal.Compare(a, b);
        for (var i = 0; i < 4; i++)
        {
            if (coreA[i] != coreB[i]) return coreA[i].CompareTo(coreB[i]);
        }
        if (preA is null && preB is null) return 0;
        if (preA is null) return 1;  // stable outranks a prerelease of the same core
        if (preB is null) return -1;
        var idsA = preA.Split('.');
        var idsB = preB.Split('.');
        for (var i = 0; i < Math.Max(idsA.Length, idsB.Length); i++)
        {
            if (i >= idsA.Length) return -1; // a shorter prerelease ranks below a longer one
            if (i >= idsB.Length) return 1;
            var numA = long.TryParse(idsA[i], out var na);
            var numB = long.TryParse(idsB[i], out var nb);
            if (numA && numB) { if (na != nb) return na.CompareTo(nb); }
            else if (numA) return -1;       // numeric identifiers rank below alphanumeric
            else if (numB) return 1;
            else { var c = StringComparer.Ordinal.Compare(idsA[i], idsB[i]); if (c != 0) return c; }
        }
        return 0;
    }

    private static (int[]? Core, string? Pre) SplitCorePre(string v)
    {
        var dash = v.IndexOf('-');
        var coreText = dash < 0 ? v : v[..dash];
        var pre = dash < 0 ? null : v[(dash + 1)..];
        var plus = pre?.IndexOf('+') ?? -1;
        if (plus >= 0) pre = pre![..plus];
        var parts = coreText.Split('.');
        if (parts.Length is < 1 or > 4) return (null, pre);
        var core = new int[4];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], out core[i]) || core[i] < 0) return (null, pre);
        return (core, string.IsNullOrEmpty(pre) ? null : pre);
    }

    // an EXACT version constraint: a stable parse, or a specific prerelease (a '-' with a
    // parseable core) — both are semver-comparable, so an update from them is deterministic.
    // Floating/range shapes (6.*, [1.0,), redacted) stay unresolved: those genuinely could
    // admit anything (the N3 law — its scope is now precise: imprecise constraints only).
    internal static bool IsExactVersion(string constraint)
    {
        if (constraint.Length == 0 || constraint.StartsWith("redacted:", StringComparison.Ordinal)) return false;
        if (ParseCorePublic(constraint) is not null) return true;
        var dash = constraint.IndexOf('-');
        if (dash <= 0 || ParseCorePublic(constraint[..dash]) is null) return false;
        var pre = constraint[(dash + 1)..]; // the prerelease grammar: dot-separated identifiers of [0-9A-Za-z-], no wildcards — "beta.*" is a floating shape
        return pre.Length > 0 && pre.Split('.').All(id => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    internal static bool IsExactPin(string constraint) =>
        constraint.Length > 0 && !constraint.StartsWith("redacted:") && ParseCore(constraint) is not null;
    static int[]? ParseCore(string v)
    {
        var parts = v.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0 || (nums[i] == 0 && parts[i].Length > 1)) return null;
        return nums;
    }

    // ---- note templates (SPEC-009 §6 — exhaustive) ----
    static string N1(string repo, string pkg) => $"no evidenced direct edit site for {pkg} in {repo} — exposure is transitive or the constraint is not an exact pin; bump the direct chain or pin explicitly (human decision)";
    static string N2() => $"unit must republish before downstream edits take effect; its own version-bump site is not indexed in V0";
    static string N3(string repo, string pkg, string kind) => $"constraint for {pkg} in {repo} is {kind}; v1 rewrites exact pins only";
    static string N4(string repo, string pkg, string version, string newVersion) => $"{repo} pins {pkg} at {version}, already at or above {newVersion} — no edit, never a downgrade";

    // SPEC-010: the verification + per-wave patch core, shared by `ua apply --repo` and `ua push`
    // (push runs it against a temporary WORKTREE of the base, so verification always targets the
    // tree being committed). Writes wave-N.patch files into patchDir; refuses (exit 6) on any site.
    internal static int WriteVerifiedPatches(ApplyManifest manifest, BoundCheckout? checkout, string patchDir)
    {
        if (checkout is null && manifest.Waves.Any(w => w.Units.Any(u => u.Edits is { Count: > 0 })))
        { Console.Error.WriteLine("error: an edit cannot be verified without a checkout"); return RefusalExit; }
        foreach (var w in manifest.Waves)
        {
            var anyUnit = w.Units.Count > 0;
            var edited = new List<(string Path, string Resolved, string Text, List<(int Line, string Old, string New, int Col)> Changes)>();
        var verifiedTexts = new Dictionary<string, (string Resolved, string Text)>(FsIdentity); // per-RESOLVED-file snapshot (PR6 r11-r13)
            foreach (var u in w.Units)
            {
                foreach (var e in u.Edits ?? new List<ApplyEdit>())
                {
                    var (ok, err, change) = checkout is null ? (false, "no checkout to verify against", null) : VerifySite(checkout, e, verifiedTexts);
                    if (!ok)
                    {
                        Console.Error.WriteLine($"error: {err}");
                        return RefusalExit;
                    }
                    if (change is null) continue;
                    // PR6 Baz r12: aggregate by the RESOLVED identity — two raw aliases of one file (a
                    // symlink) are ONE file: one snapshot, one patch section (duplicate sections would
                    // fail git apply). The header keeps the ordinal-first raw path (edits arrive sorted).
                    var file = edited.FirstOrDefault(x => FsIdentity.Equals(x.Resolved, change!.Value.Resolved));
                    if (file.Resolved is null) edited.Add((e.Path, change!.Value.Resolved, change!.Value.Text, new List<(int, string, string, int)> { (change!.Value.Line, change!.Value.Old, change!.Value.New, change!.Value.Col) }));
                    else if (!file.Changes.Contains((change!.Value.Line, change!.Value.Old, change!.Value.New, change!.Value.Col)))
                        file.Changes.Add((change!.Value.Line, change!.Value.Old, change!.Value.New, change!.Value.Col)); // PR6 Baz r13: the SAME occurrence evidenced via two aliases replaces ONCE
                }
            }
            if (edited.Count == 0)
            {
                if (anyUnit) File.WriteAllText(Path.Combine(patchDir, $"wave-{w.Index}.patch"), ""); // honest empty patch (acceptance 2a)
                continue;
            }
            var sb = new StringBuilder();
            foreach (var (path, resolvedPath, verifiedText, changes) in edited.OrderBy(x => x.Path, StringComparer.Ordinal))
            {
                _ = resolvedPath; // retained for diagnostics; the DIFF reads the VERIFIED bytes below
                var text = verifiedText; // PR6 Codex r10: the exact bytes VerifySite read — the filesystem is never consulted a second time
                var crlf = text.Contains("\r\n");
                var hadFinalNewline = text.EndsWith("\n");
                var raw = text.Split('\n');
                var before = raw.Select(l => l.TrimEnd('\r')).ToList();
                if (before.Count > 0 && before[^1] == "" && hadFinalNewline) before.RemoveAt(before.Count - 1); // trailing split artifact
                var after = before.ToList();
                // PR6 Baz r1: replace EXACTLY the verified occurrence (line + column), bottom-up and
                // right-to-left within a line — a same-line neighbor carrying the identical version
                // attribute is never rewritten by a site that did not verify it.
                foreach (var g in changes.GroupBy(c => c.Line).OrderByDescending(g => g.Key))
                    foreach (var (line, old, @new, col) in g.OrderByDescending(c => c.Col))
                        after[line - 1] = after[line - 1].Remove(col, old.Length).Insert(col, @new);
                var nl = crlf ? "\r\n" : "\n";
                sb.Append(UnifiedDiff(path, before.ToArray(), after.ToArray(), nl, hadFinalNewline));
            }
            File.WriteAllText(Path.Combine(patchDir, $"wave-{w.Index}.patch"), sb.ToString());
        }

        return 0;
    }

    // ---- site verification (SPEC-009 §5): exactly one full-selector match in the window ----
    // The one verifier of an edit's occurrence: apply and push call it for every edit of a manifest (again,
    // at patch time), ua update at decision time and once more before it writes.

    internal static (bool Ok, string Error, (int Line, string Old, string New, int Col, string Resolved, string Text)? Change) VerifySite(BoundCheckout checkout, ApplyEdit e, Dictionary<string, (string Resolved, string Text)> verifiedByResolved)
    {
        // PR6 Baz r7/Codex r8: the edit's Path is untrusted evidence — it must resolve INSIDE the
        // canonical checkout with EVERY symlink component (and chained links) resolved (an ancestor
        // symlinked directory escapes FileInfo.LinkTarget checks), and carry no control characters
        // (a newline forges patch headers; a tab corrupts unified-diff filename delimiters).
        if (e.Path.Any(char.IsControl)) // C0, DEL, and the Unicode C1 range alike (PR6 Codex r9)
            return (false, "stale evidence: edit path contains control characters — refused", null);
        // the path is evidence: it reaches the filesystem only through the checkout's reader
        var (resolved0, why0) = checkout.Resolve(e.Path);
        if (resolved0 is null) return (false, $"stale evidence: {e.Path} — {why0} — refused", null);
        var resolved = resolved0;
        var read = checkout.Read(e.Path);
        if (!read.Read) return (false, $"stale evidence: {e.Path} {read.Why}", null);
        var text = read.Text!; // ONE read per RESOLVED file (PR6 Codex r10/r11 + Baz r12): raw-path aliases share the reader's snapshot
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        // window: ±2 around the COMPLETE evidence span (PR14 Q1/C2) — a multiline element's value
        // can sit several lines below its opening tag.
        var start = Math.Max(1, e.Line - 2);
        var end = Math.Min(lines.Length, (e.EndLine ?? e.Line) + 2);
        var patterns = AttrPatterns(e.Attribute, e.OldVersion, e.NewVersion);
        var matches = new List<(int Line, string Old, string New, int Col, string Resolved, string Text)>();
        if (!verifiedByResolved.ContainsKey(resolved)) verifiedByResolved[resolved] = (resolved, text); // cache AFTER the read is known good; refusal paths never pollute it
        for (var i = start; i <= end; i++)
        {
            var line = lines[i - 1];
            // PR14 Q3/C-P1: the line must NAME THE TARGET PACKAGE. R2-1 tightens further: the version
            // match must live in the SAME XML ELEMENT as the package id — minified files put several
            // elements on one line, and a neighbor's attribute must never satisfy this site.
            foreach (var (spanStart, spanEnd) in ElementSpansNaming(line, e)) // SPEC-021 §2(d): the site's OWN evidenced spelling; the file matcher itself stays Ordinal
            {
                var span = line[spanStart..(spanEnd + 1)];
                foreach (var (oldText, newText) in patterns)
                    for (var idx = span.IndexOf(oldText, StringComparison.Ordinal); idx >= 0; idx = span.IndexOf(oldText, idx + 1, StringComparison.Ordinal))
                        matches.Add((i, oldText, newText, spanStart + idx, resolved, text)); // ABSOLUTE column (PR6 Baz r1) + the resolved path AND the bytes actually verified (PR6 Codex r9/r10)
            }
        }
        if (matches.Count == 0)
            return (false, $"stale evidence: {e.Path} line ~{e.Line}: no occurrence of {e.Attribute}=\"{e.OldVersion}\" naming {e.PackageId} within the evidence window (expected {e.OldVersion})", null);
        if (matches.Count > 1)
            return (false, $"ambiguous site: {e.Path} line ~{e.Line}: {matches.Count} identical occurrences of {e.PackageId} {e.Attribute}=\"{e.OldVersion}\" — refusing to guess", null);
        return (true, "", matches[0]);
    }

    // Fragments of the line, one per OCCURRENCE of an element naming the target package: from the '<'
    // before the naming attribute to the next '>' after it. Ranges — never deduped by content: two
    // identical duplicate elements are two occurrences (ambiguity), not one.
    static List<(int Start, int End)> ElementSpansNaming(string line, ApplyEdit e)
    {
        var spans = new List<(int Start, int End)>();
        var packageId = e.PackageId; // SPEC-021 §2(d): the SITE's evidenced spelling — matched Ordinal (never folded)
        var namers = e.Kind == "E4"
            ? new[] { $"id=\"{packageId}\"", $"id='{packageId}'" }
            : new[] { $"Include=\"{packageId}\"", $"Include='{packageId}'", $"Update=\"{packageId}\"", $"Update='{packageId}'" };
        foreach (var namer in namers)
        {
            for (var idx = line.IndexOf(namer, StringComparison.Ordinal); idx >= 0; idx = line.IndexOf(namer, idx + 1, StringComparison.Ordinal))
            {
                var open = line.LastIndexOf('<', idx);
                if (open < 0) open = 0;
                var close = line.IndexOf('>', idx);
                if (close < 0) close = line.Length - 1;
                if (!spans.Contains((open, close))) spans.Add((open, close));
            }
        }
        return spans;
    }

    static List<(string Old, string New)> AttrPatterns(string attribute, string oldVersion, string newVersion)
    {
        // E2's PackageVersion/Version resolves to the item's Version attribute
        var attr = attribute == "PackageVersion/Version" ? "Version" : attribute;
        return new List<(string, string)>
        {
            ($"{attr}=\"{oldVersion}\"", $"{attr}=\"{newVersion}\""),
            ($"{attr}='{oldVersion}'", $"{attr}='{newVersion}'"),
            ($"<{attr}>{oldVersion}</{attr}>", $"<{attr}>{newVersion}</{attr}>"),
        };
    }

    // ---- unified diff (minimal, deterministic: 3 context lines, one hunk run per changed region) ----

    static string UnifiedDiff(string path, string[] before, string[] after, string nl, bool finalNewline)
    {
        // Line-level diff (apply edits are in-place line rewrites): equal lines are context,
        // changed positions emit -old then +new. Hunks carry 3 context lines, deterministic order.
        var changed = new List<int>();
        for (int i = 0; i < Math.Max(before.Length, after.Length); i++)
        {
            var b = i < before.Length ? before[i] : null;
            var a = i < after.Length ? after[i] : null;
            if (b != a) changed.Add(i);
        }
        if (changed.Count == 0) return "";
        var sb = new StringBuilder();
        sb.Append("--- a/").Append(path).Append('\n');
        sb.Append("+++ b/").Append(path).Append('\n');
        int k = 0;
        while (k < changed.Count)
        {
            // group changes whose contexts would overlap or touch
            int groupStart = changed[k];
            int groupEnd = changed[k];
            while (k + 1 < changed.Count && changed[k + 1] <= groupEnd + 6) { k++; groupEnd = changed[k]; }
            int ctxStart = Math.Max(0, groupStart - 3);
            int ctxEnd = Math.Min(Math.Max(before.Length, after.Length) - 1, groupEnd + 3);
            int bLen = Math.Min(before.Length, ctxEnd + 1) - Math.Min(before.Length, ctxStart);
            int aLen = Math.Min(after.Length, ctxEnd + 1) - Math.Min(after.Length, ctxStart);
            if (bLen <= 0 && aLen <= 0) { k++; continue; }
            sb.Append("@@ -").Append(Math.Min(before.Length, ctxStart) + 1).Append(',').Append(bLen)
              .Append(" +").Append(Math.Min(after.Length, ctxStart) + 1).Append(',').Append(aLen).Append(" @@").Append(nl);
            bool Last(int i) => i == Math.Max(before.Length, after.Length) - 1 && !finalNewline;
            for (int i = ctxStart; i <= ctxEnd; i++)
            {
                var b = i < before.Length ? before[i] : null;
                var a = i < after.Length ? after[i] : null;
                if (b == a) { sb.Append(' ').Append(b); if (!Last(i)) sb.Append(nl); else sb.Append(nl).Append("\\ No newline at end of file").Append(nl); }
                else
                {
                    if (b is not null) { sb.Append('-').Append(b); if (!Last(i)) sb.Append(nl); else sb.Append(nl).Append("\\ No newline at end of file").Append(nl); }
                    if (a is not null) { sb.Append('+').Append(a); if (!Last(i)) sb.Append(nl); else sb.Append(nl).Append("\\ No newline at end of file").Append(nl); }
                }
            }
            k++;
        }
        return sb.ToString();
    }

    // ---- canonical manifest writer (SPEC-009 §6: 2-space, LF, trailing newline) ----

    public static string WriteManifest(ApplyManifest m)
    {
        var sb = new StringBuilder();
        sb.Append("{\n");
        Str(sb, 1, "schemaVersion"); sb.Append(": "); Str(sb, m.SchemaVersion); sb.Append(",\n");
        Str(sb, 1, "delta"); sb.Append(": {\n");
        Str(sb, 2, "packageName"); sb.Append(": "); Str(sb, m.Delta.PackageName); sb.Append(",\n");
        Str(sb, 2, "ecosystem"); sb.Append(": "); Str(sb, m.Delta.Ecosystem); sb.Append(",\n");
        Str(sb, 2, "changeType"); sb.Append(": "); Str(sb, m.Delta.ChangeType); sb.Append(",\n");
        Str(sb, 2, "oldVersion"); sb.Append(": "); Str(sb, m.Delta.OldVersion); sb.Append(",\n");
        Str(sb, 2, "newVersion"); sb.Append(": "); Str(sb, m.Delta.NewVersion); sb.Append("\n");
        sb.Append("  },\n");
        Str(sb, 1, "waves"); sb.Append(": [\n");
        for (int w = 0; w < m.Waves.Count; w++)
        {
            var wave = m.Waves[w];
            sb.Append("    {\n");
            Str(sb, 3, "index"); sb.Append(": ").Append(wave.Index).Append(",\n");
            Str(sb, 3, "status"); sb.Append(": "); Str(sb, wave.Status); sb.Append(",\n");
            if (wave.Condition is not null) { Str(sb, 3, "condition"); sb.Append(": "); Str(sb, wave.Condition); sb.Append(",\n"); }
            if (wave.BlockedOn is not null) { Str(sb, 3, "blockedOn"); sb.Append(": "); Str(sb, wave.BlockedOn); sb.Append(",\n"); }
            Str(sb, 3, "prerequisites"); sb.Append(": ");
            AppendStrArray(sb, wave.Prerequisites, 3);
            sb.Append(",\n");
            Str(sb, 3, "units"); sb.Append(": [\n");
            for (int u = 0; u < wave.Units.Count; u++)
            {
                var unit = wave.Units[u];
                sb.Append("        {\n");
                Str(sb, 5, "repo"); sb.Append(": "); Str(sb, unit.Repo); sb.Append(",\n");
                Str(sb, 5, "action"); sb.Append(": "); Str(sb, unit.Action); sb.Append(",\n");
                if (unit.Note is not null) { Str(sb, 5, "note"); sb.Append(": "); Str(sb, unit.Note); sb.Append(",\n"); }
                if (unit.Edits is { Count: > 0 })
                {
                    Str(sb, 5, "edits"); sb.Append(": [\n");
                    for (int e = 0; e < unit.Edits.Count; e++)
                    {
                        var ed = unit.Edits[e];
                        sb.Append("            {\n"); // edit object at pad 12; fields at 14
                        Str(sb, 7, "kind"); sb.Append(": "); Str(sb, ed.Kind); sb.Append(",\n");
                        Str(sb, 7, "path"); sb.Append(": "); Str(sb, ed.Path); sb.Append(",\n");
                        Str(sb, 7, "attribute"); sb.Append(": "); Str(sb, ed.Attribute); sb.Append(",\n");
                        Str(sb, 7, "oldVersion"); sb.Append(": "); Str(sb, ed.OldVersion); sb.Append(",\n");
                        Str(sb, 7, "newVersion"); sb.Append(": "); Str(sb, ed.NewVersion); sb.Append(",\n");
                        Str(sb, 7, "line"); sb.Append(": ").Append(ed.Line); sb.Append(",\n");
                        Str(sb, 7, "evidenceKind"); sb.Append(": "); Str(sb, ed.EvidenceKind);
                        // SPEC-021 §2 (R1-2): the site's evidenced spelling rides the manifest ONLY when it
                        // differs from delta.packageName — zero churn on the variant-free corpus, replayable where it matters
                        if (!string.Equals(ed.PackageId, m.Delta.PackageName, StringComparison.Ordinal)) { sb.Append(",\n"); Str(sb, 7, "packageId"); sb.Append(": "); Str(sb, ed.PackageId); }
                        if (ed.Shared) { sb.Append(",\n"); Str(sb, 7, "shared"); sb.Append(": true"); }
                        sb.Append("\n            }").Append(e < unit.Edits.Count - 1 ? "," : "").Append("\n");
                    }
                    sb.Append("          ]\n");
                }
                else sb.Append("        \"edits\": []\n");
                sb.Append("        }").Append(u < wave.Units.Count - 1 ? "," : "").Append("\n");
            }
            sb.Append("    ]\n");
            sb.Append("    }").Append(w < m.Waves.Count - 1 ? "," : "").Append("\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }

    static void AppendStrArray(StringBuilder sb, List<string> items, int ind)
    {
        if (items.Count == 0) { sb.Append("[]"); return; }
        sb.Append("[\n");
        for (int i = 0; i < items.Count; i++) { Pad(sb, ind + 1); Str(sb, items[i]); sb.Append(i < items.Count - 1 ? "," : "").Append('\n'); }
        Pad(sb, ind); sb.Append(']');
    }
    static void Pad(StringBuilder sb, int ind) { for (int i = 0; i < ind * 2; i++) sb.Append(' '); }
    static void Str(StringBuilder sb, int ind, string key) { Pad(sb, ind); Str(sb, key); }
    static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                default: if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4")); else sb.Append(ch); break;
            }
        }
        sb.Append('"');
    }
}
