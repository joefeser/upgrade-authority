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
                if (sites.Edits.Count == 0 && sites.Owners.Count == 0 && sites.HighestSatisfied is null && sites.Versioned > 0 && sites.Unresolved == 0)
                {
                    // every versioned site the evidence names is settled and none is an edit: this IS the diagnosis —
                    // a constraint template would misname it
                    if (sites.AllRefused)
                    {
                        aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = With("no edit for " + target + " in " + repo + ": every candidate site is " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal))) });
                        continue;
                    }
                    var lines = new List<string> { "no edit for " + target + " in " + repo + ": no site the evidence names is one a project resolves it through" + (sites.Kept.Count > 0 ? " — " + string.Join("; ", sites.Kept.Distinct(StringComparer.Ordinal)) : "") };
                    if (sites.Refused.Count > 0) lines.Add("no edit: " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal)));
                    if (auditNote is not null) lines.Add(auditNote);
                    aw.Units.Add(new ApplyUnit { Repo = repo, Action = "no-edit-site", Note = string.Join(" | ", lines) });
                    continue;
                }

                if (sites.Edits.Count > 0) aw.Units.Add(new ApplyUnit { Repo = repo, Action = "edit", Edits = sites.Edits, Note = string.Join(" | ", new[] { keptNote, auditNote, sites.Refused.Count == 0 ? null : "no edit: " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal)) }.Where(x => x is not null)) is { Length: > 0 } unitNote ? unitNote : null });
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
    // version at a located line; it is the site its project's resolution goes through (EffectiveOwners, §27);
    // and a checkout verified for this repository at the evidence revision establishes it AND the site
    // verifier finds exactly one occurrence of the version there. Without a verified checkout nothing is
    // an edit: every candidate site is named as advisory, with the reason there is no checkout. With
    // one, a site it does not establish is refused, with the reason. Neither is ever listed as an edit.
    internal sealed class SiteSet
    {
        public List<ApplyEdit> Edits = new();       // actionable: established and verified in the checkout
        public List<Fact> Owners = new();           // the sites each project's resolution goes through
        public int Versioned;                       // sites the evidence names with a version at a line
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
        d.Versioned = rows.Concat(audit).Count(f => f.Line is not null && f.DeclaredConstraint.Length > 0);
        // which site each project's resolution goes through, as the verified checkout shows it — or why that is not established
        var (owners, kept, unlocated, refused) = EffectiveOwners(repo, target, rows, audit, checkout, refusals);
        d.Owners = owners; d.Kept = kept; d.Refused = refused.List; d.AllRefused = refused.All;
        var unresolved = unlocated;
        var verifiedTexts = new Dictionary<string, (string Resolved, string Text)>(FsIdentity); // per-RESOLVED-file snapshot (PR6 r11-r13)
        foreach (var f in owners)
        {
            // a site is shared when it stands in a file every project around it imports, not in one project's own file
            var (kind, attr, shared) = f.ConstraintSource switch
            {
                "Directory.Packages.props" => ("E2", "PackageVersion/Version", true),
                "VersionOverride" => ("E3", "VersionOverride", !Effective.IsProject(f.Path)),
                _ => f.Format == "packages.config" ? ("E4", "version", false) : ("E1", "Version", !Effective.IsProject(f.Path)),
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

    // ---- which site a project resolves a package through (docs/contracts/ua-dependency-graph-v0.md §27) ----
    // `rows` are the package's consumer rows in `repo`, `audit` the operations the scan keeps beside them: together
    // every site the evidence names with a version at a line. Which of them a project's resolution goes through is
    // read from the verified checkout in MSBuild's evaluation order (Effective) — never from the rows' own order,
    // never "the nearest pin". A row is an owner only when that reading puts a project's version at the row's own
    // line, kind and version; a site outside the project's own file is an edit only when every project the checkout
    // lists is settled for the package. Every other row is kept or refused and says for which project and why.
    // Nothing is dropped.
    internal static (List<Fact> Owners, List<string> Kept, int Unlocated, (List<string> List, bool All) Refused) EffectiveOwners(string repo, string target, List<Fact> rows, List<Fact> audit, BoundCheckout checkout, List<string>? refusals)
    {
        static string Site(Fact f) => $"{f.Path}:{f.Line?.ToString() ?? "?"}";
        static string Key(Fact f) => $"{f.Path}:{f.Line}:{f.ConstraintSource}:{f.DeclaredConstraint}";
        var sites = rows.Concat(audit).Where(f => f.Line is not null && f.DeclaredConstraint.Length > 0).DistinctBy(Key, Fs.Identity).ToList(); // one entry per site, whichever row states it
        var owners = new List<Fact>();
        var kept = new List<string>();
        var refused = new List<string>();
        var settled = new HashSet<Fact>();
        void Refuse(Fact f, string why) { refused.Add($"{Site(f)} {f.DeclaredConstraint} — {why}"); settled.Add(f); }
        void Keep(Fact f, string why) { kept.Add($"{Site(f)} {f.DeclaredConstraint} — {why}"); settled.Add(f); }
        // evidence and checkout disagree about the operation at a site: stale evidence, and the run does not read as a
        // clean "nothing to do"
        void Disagrees(Fact f, string op)
        {
            Refuse(f, $"the checkout states {op} where the evidence states {f.Operation}; rescan");
            refusals?.Add($"stale evidence: {Site(f)} {f.DeclaredConstraint} — the checkout states {op} where the evidence states {f.Operation} — refused");
        }
        // what the scan states of a site ua has no reviewed reading of — a guard, a removal, an asset filter — refuses
        // that site on the scan's word, whether or not the checkout settles a project for the package
        bool ScanStated(Fact f)
        {
            var reason = f.OperationReason is { } r && r != "modification" ? r : null;
            if (reason is null && f.Guards is null) return false;
            Refuse(f, reason is null
                ? $"the scan states guards for this site and ua has no reviewed reading of them (guards: {f.Guards})"
                : $"the scan states {reason} for this site and ua has no reviewed reading of it" + (f.Guards is null ? "" : $" (guards: {f.Guards})"));
            return true;
        }

        // 1. every site is in a file the reader vouches for at the evidence revision. One that is not is stale
        //    evidence: it is refused, and the run does not read as a clean "nothing to do"
        foreach (var f in sites)
        {
            var file = checkout.Read(f.Path);
            if (file.Read) continue;
            var why = file.Why == SiteText.Missing ? "the file does not exist in the checkout at the evidence revision" : "not read — " + file.Why;
            Refuse(f, why);
            refusals?.Add($"stale evidence: {Site(f)} {f.DeclaredConstraint} — {why} — refused");
        }
        // 2. a packages.config entry is established by its format: that format has no modification operation
        foreach (var f in sites.Where(f => !settled.Contains(f) && f.Format == "packages.config")) { owners.Add(f); settled.Add(f); }
        // an unlocated exact pin has no place to edit: an evidence gap (PR6 Codex r5), never a superseded site
        var unlocated = rows.Count(f => f.ConstraintSource != "Directory.Packages.props" && f.Line is null && IsExactPin(f.DeclaredConstraint));
        var everything = rows.Concat(audit).ToList();

        // 3. the checkout's own answer, for every project file it lists
        var index = Effective.Of(checkout);
        var projects = index.Projects.Select(p => index.Of(p, target)).ToList();
        var unresolved = projects.Where(v => v.Why is not null).ToList();
        // a file the reader could not vouch for, in the evaluation of a project the evidence holds a site for
        foreach (var v in unresolved.Where(v => v.Unreadable && sites.Any(f => !settled.Contains(f) && f.Projects.Contains(v.Project, Fs.Identity))))
            refusals?.Add($"{v.Project}: {v.Why} — refused");

        // 4. a project's site claims the evidence row that stands there — at its line or the line its value stands
        //    on, with its kind and version. Nothing is invented: a site the evidence holds no row for is named.
        foreach (var v in projects)
        {
            if (v.Site is not { } s) continue;
            var kind = s.Kind == "E2" ? "Directory.Packages.props" : s.Kind == "E3" ? "VersionOverride" : "Project";
            var shared = !Fs.Identity.Equals(s.Path, v.Project);
            var matching = sites.Where(f => Fs.Identity.Equals(f.Path, s.Path) && (f.Line == s.Line || f.Line == s.ValueLine) && f.ConstraintSource == kind && f.DeclaredConstraint == s.Version).ToList();
            var claims = matching.Where(f => !settled.Contains(f)).ToList(); // a row already settled for another project at the same site needs no second outcome
            if (matching.Count == 0)
            {
                // the evidence knows the site but not its line: the evidence gap ConstraintKind names, never an invented location
                if (everything.Any(f => f.Line is null && Fs.Identity.Equals(f.Path, s.Path) && f.ConstraintSource == kind && f.DeclaredConstraint == s.Version)) { unlocated++; continue; }
                refused.Add($"{s.At} {s.Version} — the site {(shared ? "a project" : v.Project)} resolves {target} through is not in the evidence; rescan");
                refusals?.Add($"stale evidence: the site {s.At} {s.Version} that {(shared ? "a project" : v.Project)} resolves {target} through is not in the evidence — refused");
                continue;
            }
            if (claims.Count == 0) continue;
            // the evidence's own word about the site it claimed — the two findings step 5 makes for a site left. A row the
            // checkout settled a project for was made an owner on the checkout's word alone: the estate run edited a
            // reference the scan states is an asset filter, not a modification
            var at = index.At(s.Path, s.Line, target);
            if (at.Count != 1)
            {
                refused.Add($"{s.At} — cannot identify one package element at this line");
                foreach (var c in claims) settled.Add(c);
                continue;
            }
            var statedOp = at[0].Op;
            foreach (var c in claims.Where(c => c.Operation is not null && statedOp != c.Operation).ToList())
            { Disagrees(c, statedOp); claims.Remove(c); }
            foreach (var c in claims.Where(ScanStated).ToList()) claims.Remove(c);
            if (claims.Count == 0) continue;
            // one element naming several packages carries one version for all of them: editing it for this package
            // would move the others without a wave, a ceiling or a plan of their own
            var ids = at[0].Ids;
            if (ids.Count > 1)
            {
                refused.Add($"{s.At} {s.Version} — the element names {ids.Count} packages in one element ({string.Join("; ", ids)}): its one version moves them all, and ua does not edit it");
                foreach (var c in claims) settled.Add(c);
                continue;
            }
            if (shared && (unresolved.Count > 0 || index.ListingGaps.Count > 0))
            {
                // a site outside any project's own file may govern every project: one that is not settled blocks it
                var why = unresolved.Count > 0
                    ? $"{unresolved[0].Project}'s use of {target} is not established ({unresolved[0].Why})" + (unresolved.Count > 1 ? $", and {unresolved.Count - 1} more project(s) are unresolved" : "")
                    : "the checkout's project files could not all be listed (" + index.ListingGaps[0] + ")";
                refused.Add($"{s.At} {s.Version} — the site is shared, and {why}");
                foreach (var c in claims) settled.Add(c);
                continue;
            }
            foreach (var c in claims) { owners.Add(c); settled.Add(c); }
        }

        // 5. every site left is kept or refused, and says which project and why
        foreach (var f in sites.Where(f => !settled.Contains(f)))
        {
            // evidence and checkout disagree about what stands at the site — nothing there, the same thing twice, or
            // another operation than the evidence states: stale evidence, and the run does not read as a clean
            // "nothing to do". What stands there once, stating what the evidence states, is read on.
            // a scan may report a metadata value on the line it stands on: the element is found by that line too
            var at = index.At(f.Path, f.Line!.Value, target);
            if (at.Count == 0) at = index.AtValue(f.Path, f.Line!.Value, target);
            var op = at.Count == 1 ? at[0].Op : "";
            if (at.Count == 0)
            { Refuse(f, "the checkout at the evidence revision names no " + target + " there; rescan"); refusals?.Add($"stale evidence: {Site(f)} {f.DeclaredConstraint} — the checkout at the evidence revision names no {target} there — refused"); continue; }
            if (at.Count > 1 && at.GroupBy(e => (e.Item, e.Op)).Any(g => g.Count() > 1))
            { Refuse(f, $"the checkout names {target} at that line as {string.Join(" and then ", at.Select(e => e.Item + " " + e.Op))}: no single site is there; rescan"); refusals?.Add($"stale evidence: {Site(f)} {f.DeclaredConstraint} — the checkout names the package more than once at that line — refused"); continue; }
            if (f.Operation is not null && op.Length > 0 && op != f.Operation) { Disagrees(f, op); continue; }
            if (ScanStated(f)) continue;
            var named = f.Projects.Select(p => projects.FirstOrDefault(v => Fs.Identity.Equals(v.Project, p))).OfType<Effective.Verdict>().ToList();
            var broken = named.FirstOrDefault(v => v.Why is not null);
            if (broken is not null) { Refuse(f, $"{broken.Project}: {broken.Why}"); continue; }
            var through = named.FirstOrDefault(v => v.Site is not null);
            if (through?.Site is { } other)
            { Keep(f, (named.Count == 1 ? through.Project + " resolves" : named.Count + " project(s) resolve") + $" {target} through {other.At}, not here"); continue; }
            // nothing the evidence names is in effect for any project: the checkout does not establish the site
            var detail = named.FirstOrDefault(v => v.Detail is not null);
            Refuse(f, detail?.Detail ?? (unresolved.Count > 0
                ? $"no project in the checkout is established to resolve {target} through it ({unresolved.Count} project(s) unresolved)"
                : $"no project in the checkout resolves {target} through it"));
        }
        var ownerRows = owners.DistinctBy(Key, Fs.Identity).ToList();
        return (ownerRows, kept, unlocated, (refused, refused.Count > 0 && kept.Count == 0 && ownerRows.Count == 0));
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
