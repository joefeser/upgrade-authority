namespace UpgradeAuthority;

public sealed class UaException(string message) : Exception(message);

// SPEC-002 fusion + SPEC-003 planning. The merged golden corpus is normative:
// every emitted string matches it byte-exactly. Wording variants key on input
// properties (format: packages.config vs cpm vs packagereference; external vs
// internal target) — never on fixture identity.
public sealed class Engine
{
    // SPEC-003 section 4.1, also checked by tools/templates.mjs.
    enum Prerequisite { T1, T4, T5, T6a, T7a, T8a, T9, T11a }

    readonly ProducerEvidence _pe; readonly OwnershipFile _ow; readonly PackageEvidence _px;
    readonly DeltaChange _c; readonly List<LockfileRows> _lockRepos = new(); // SPEC-008: 0..n lockfile repos (one entry per repo)
    readonly bool _hasDelta; // estate-first flow: registry/drift/audit load delta-less fixtures; only BuildPlan demands one
    public bool HasDelta => _hasDelta;
    readonly EstateScope? _scope; // SPEC-017: optional estate scope echo
    readonly Dictionary<string, string> _depsFreshness = new(); // SPEC-019 §5.3: repo -> fresh|stale|none|fresh-by-build; absent entry = conservative
    HashSet<string>? _affectedPkgsForReasons; // set in BuildPlan before BuildRepo runs (stale-reason scope)
    readonly HashSet<string> _archivedKeys = new(StringComparer.Ordinal); // archived.v0: full fixture repo keys
    readonly HashSet<string> _archivedLeafs = new(StringComparer.Ordinal); // archived.v0: folder-name leaves (scan-estate writes these)
    internal bool IsArchived(string repo) => _archivedKeys.Contains(repo) || _archivedLeafs.Contains(RepoLeaf(repo));
    static string RepoLeaf(string repo)
    {
        var t = repo.TrimEnd('/');
        var cut = t.LastIndexOfAny(new[] { '/', ':' });
        var leaf = cut >= 0 ? t[(cut + 1)..] : t;
        return leaf.EndsWith(".git", StringComparison.Ordinal) ? leaf[..^4] : leaf;
    }
    BuildFreshnessFile? _pendingFreshness; // ctor staging: applied once mirrors are loaded
    string _lockKind = "lockfile-rows.v0"; // evidence kind cites the input's actual schemaVersion (SPEC-007 §5.6)

    readonly Dictionary<string, List<string>> _produced = new();
    readonly List<(string Repo, ProducerEntry Entry)> _producerRows = new(); // SPEC-021 (PR6 r3): normalized at ctor under this engine's mirrors
    readonly Dictionary<string, List<string>> _producerRepos = new(StringComparer.OrdinalIgnoreCase); // SPEC-021 §2(c): keys are the folded form
    readonly HashSet<string> _external = new(StringComparer.OrdinalIgnoreCase); // SPEC-021 §2(c)
    readonly Dictionary<string, string> _team = new();
    readonly Dictionary<string, List<Fact>> _facts = new();
    // declaration eligibility (Eligibility in Models.cs): the package rows that are edit-site metadata
    // only — they establish no membership, so they are kept OUT of _facts (every rule, apply's sites
    // and the graph's declared edges read that index) and kept HERE so the plan and the graph can say
    // what they could not establish. Never consulted by a planner rule.
    readonly Dictionary<string, List<Fact>> _unqualified = new();
    readonly Dictionary<string, List<Fact>> _sourceRows = new();   // every row as ingested, per repository (contract §25)
    readonly Dictionary<string, List<string>> _spanning = new();    // repository → the revisions its rows were taken at, when more than one
    internal IReadOnlyDictionary<string, List<Fact>> SourceRowsView => _sourceRows;
    internal IReadOnlyDictionary<string, List<string>> SpanningRevisions => _spanning;
    readonly Dictionary<string, List<LockRow>> _lockRows = new();
    readonly Dictionary<string, ScanCoverage> _coverage = new();
    readonly Dictionary<(string Repo, string Pkg), string> _pubStatus = new();
    readonly HashSet<(string Repo, string Pkg)> _publicationConflicts = new();
    readonly Dictionary<string, (string Producer, string Pkg)> _dEdge = new();
    // dependency-graph v0 §13B: the repo-structure channel, normalized under this engine's mirrors.
    // READ-ONLY evidence for the graph — no planner rule consults it (every planner path is unchanged).
    readonly Dictionary<string, RepoStructureRepo> _structure = new(StringComparer.Ordinal);

    static readonly Dictionary<string, string> _mirrors = new(); // alias -> canonical (declared in ownership.v0)

    // SPEC-021 §2: package identity in plan/apply joins is OrdinalIgnoreCase (NuGet ids; two packages
    // differing only by case cannot exist — the safety argument). Repo identity stays exact (§6).
    internal static bool PkgEq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Pk(string pkg) => pkg.ToLowerInvariant(); // dictionary/tuple key form (house style, SPEC-007)

    internal static string NormBasic(string repo)
    {
        var r = repo.Trim();
        if (r.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) r = r[7..];
        if (r.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) r = r[8..];
        var slash = r.IndexOf('/');
        if (slash > 0) r = r[..slash].ToLowerInvariant() + r[slash..]; // lowercase host only
        r = r.TrimEnd('/');
        if (r.EndsWith(".git")) r = r[..^4];
        return r.TrimEnd('/');
    }

    // SPEC-018: drift reads the loaded inventory without planning — read-only views of the fused inputs.
    internal IReadOnlyDictionary<string, List<Fact>> FactsView => _facts;
    internal IReadOnlyDictionary<string, List<Fact>> UnqualifiedView => _unqualified;
    internal IReadOnlyDictionary<string, List<LockRow>> LockRowsView => _lockRows;

    // SPEC-020: the registry reads the same fused evidence the planner sees (post-fusion producer
    // sidecar + declared-external list) — read-only views, no planning, repo identity as the planner
    // resolves it (mirrors included).
    internal IReadOnlyList<ProducerEntry> ProducersView => _pe.Producers;
    internal IReadOnlyList<ExternalPackage> ExternalView => _pe.ExternalPackages;
    internal IReadOnlyList<OwnershipEntry> OwnershipView => _ow.Ownerships;
    internal IReadOnlyList<ScanCoverage> CoverageView => _px.ScanCoverage;
    internal string RepoIdentity(string repo) => Norm(repo);

    // dependency-graph v0 (docs/contracts/ua-dependency-graph-v0.md): the graph reads the same fused
    // evidence the planner reads. Every member below is a read-only projection of state the engine
    // already holds — none of them mutates anything, and no planner path calls them.
    internal IReadOnlyList<ProducerClaim> ClaimsView => _pe.Claims ?? _noClaims;
    static readonly List<ProducerClaim> _noClaims = new();
    internal IReadOnlyDictionary<string, RepoStructureRepo> StructureView => _structure;
    // the fused producer rows as the planner holds them: (repo normalized under this engine's mirrors, entry)
    internal IReadOnlyList<(string Repo, ProducerEntry Entry)> ProducerRowsView => _producerRows;
    internal string OwnershipOfRepo(string repo) => OwnershipOf(repo);
    internal bool RepoIsArchived(string repo) => IsArchived(repo);
    internal string PubStatusOfRow(string repo, string pkg) => PubStatusOf(repo, pkg);
    internal List<string> ProducedPkgsOf(string repo) => ProducedOf(repo);
    // the planner's PROOF gate, verbatim: a checked-in lockfile row always is; a deps.json row only
    // under a fresh / fresh-by-build verdict with a manifest hash
    internal bool RowIsProvable(string repo, LockRow r) => r.Provenance is null || (DepsFresh(repo) && !string.IsNullOrEmpty(r.Provenance.ManifestSha256));
    // the build-freshness verdict the gate consulted: fresh | stale | none | fresh-by-build, or null
    // when the fixture records none (conservative — the gate then proves nothing from deps.json)
    internal string? BuildFreshnessOf(string repo) => _depsFreshness.TryGetValue(repo, out var f) ? f : null;
    // the planner's own versioning evidence for one release unit (dominant group first)
    internal List<(string Major, string Version, List<string> Pkgs)> VersionGroupsOf(string repo) => VersionGroups(repo);
    // the scope echo plan.v1 carries (SPEC-017 §5) — null when the fixture has no scope input
    internal PlanScope? ScopeEcho() => BuildScope();
    // every repo the engine knows (producers, facts, ownership, coverage, lock repos) — the same set the campaign manifest snapshots
    internal List<string> AllReposView() => AllRepos().ToList();
    // natural compare in the planner's own order (release-unit package lists)
    internal static int NaturalCompare(string? a, string? b) => new NaturalComparer().Compare(a, b);

    // SPEC-017 §5: the plan echoes the config — deduped, ordinal (permutation-stable); the config's
    // own order never reaches the plan. Null when there is no scope input (zero churn for existing fixtures).
    PlanScope? BuildScope() => _scope is null ? null : new PlanScope
    {
        Mode = _scope.EffectiveInclude is null ? "exclude" : "include",
        IncludedCount = _scope.EffectiveInclude?.Count,
        OutOfScope = _scope.EffectiveExclude is { Count: > 0 } e ? e.OrderBy(x => x, StringComparer.Ordinal).ToList() : null,
    };

    static string Norm(string repo)
    {
        // Full identity is preserved (org-a/service != org-b/service). A short/alias spelling
        // merges onto its canonical identity ONLY through a declared mirror mapping (SPEC-001 §3).
        var basic = NormBasic(repo);
        return _mirrors.TryGetValue(basic, out var canonical) ? canonical : basic;
    }

    static readonly List<(string Repo, string Pkg)> _noDeps = new();

    public Engine(ProducerEvidence pe, OwnershipFile ow, PackageEvidence px, DeltaFile delta, List<LockfileRows> lockRepos, EstateScope? scope = null, BuildFreshnessFile? buildFreshness = null, bool hasDelta = true, ArchivedFile? archived = null, RepoStructureFile? structure = null)
    {
        if (hasDelta && delta.Changes.Count != 1)
            throw new UaException($"rejected: package-delta.v1 must contain exactly one change (found {delta.Changes.Count}); single-change planning only in V0 (SPEC-003 §1a)");
        // Package identity is ecosystem-specific (TraceMap #1033): V0 evidence is NuGet only — ingest skips every
        // other ecosystem with a named gap. A change that names another ecosystem must be refused by name here;
        // matched against NuGet evidence by spelling alone, a Python or Maven package that shares a name would
        // plan — and apply — NuGet edits. An absent ecosystem stays what it was (V0 reads it as NuGet).
        if (hasDelta && !string.IsNullOrWhiteSpace(delta.Changes[0].Ecosystem) && !string.Equals(delta.Changes[0].Ecosystem, "nuget", StringComparison.OrdinalIgnoreCase))
            throw new UaException($"rejected: package-delta.v1 change '{delta.Changes[0].PackageName}' names ecosystem '{delta.Changes[0].Ecosystem}' — V0 plans NuGet only; a package of another ecosystem is not this package even when the name is the same");
        _hasDelta = hasDelta;
        _c = hasDelta ? delta.Changes[0] : new DeltaChange(); // sentinel when absent — BuildPlan refuses before reading it
        _pe = pe; _ow = ow; _px = px; _scope = scope;
        // Mirrors load FIRST (PR6 Codex r1): the producer fold below resolves repos through Norm, so an
        // alias+canonical pair claiming one id must already map to one identity — and the STATIC map must
        // be reset before this fixture's producers read it (multi-engine processes never inherit stale mirrors).
        // Archived identity resolution ALSO waits for mirrors (review r2): an archived alias must resolve
        // to its canonical identity before the ambiguity check, or aliases never match the normalized
        // facts and archived repos keep receiving executable wave work.
        _mirrors.Clear();
        foreach (var m in ow.Mirrors)
        {
            var canonical = NormBasic(m.Canonical);
            foreach (var a in m.Aliases) _mirrors[NormBasic(a)] = canonical;
            if (NormBasic(m.Canonical) != canonical) _mirrors[NormBasic(m.Canonical)] = canonical;
        }
        var allRepoKeys = (pe.Producers.Select(x => Norm(x.Repo))
            .Concat(px.Facts.Select(x => Norm(x.Repo)))
            .Concat(ow.Ownerships.Select(x => Norm(x.Repo))))
            .Distinct(StringComparer.Ordinal).ToList();
        foreach (var a in archived?.Repos ?? new List<string>())
        {
            var key = Norm(a); // post-mirror: aliases resolve to canonical identities
            _archivedKeys.Add(key);
            if (allRepoKeys.Contains(key)) continue; // an exact fixture key: unambiguous, done
            // leaf matching is for BARE names only (review r6): a QUALIFIED key absent from this fixture
            // (an estate-wide sidecar ingested with a scoped subset) stays an exact-only match — falling
            // back to its leaf would archive host/org-b/service on an annotation for host/org-a/service
            if (key.IndexOfAny(new[] { '/', ':' }) >= 0) continue;
            var leaf = RepoLeaf(a);
            if (leaf.Length == 0) continue;
            // a LEAF only (scan-estate's folder-name carrier): if MULTIPLE fixture repos share the
            // leaf, archiving all of them by folder coincidence is a data hazard — refuse (review)
            var sharingLeaf = allRepoKeys.Where(k => RepoLeaf(k) == leaf).ToList();
            if (sharingLeaf.Count > 1)
                throw new UaException($"rejected: archived.v0 entry '{a}' is a folder leaf shared by {sharingLeaf.Count} repos ({string.Join(", ", sharingLeaf)}) — name the exact repo keys or the annotation would archive unrelated repos");
            _archivedLeafs.Add(leaf);
        }
        _pendingFreshness = buildFreshness; // normalized AFTER mirrors load (aliases must resolve like every other input)
        foreach (var e in pe.ExternalPackages) _external.Add(e.PackageId);
        // SPEC-021 §2 typed rejection: ONE sidecar claiming the same (repo, packageId) in two spellings
        // is the sidecar contradicting itself about one package — the SPEC-007 rule applied to producer
        // claims (cross-REPO variants stay legal; they meet as contradiction C-n below).
        var claimedCaseFolded = new Dictionary<(string Repo, string Pkg), string>();
        foreach (var p in pe.Producers)
        {
            var repo = Norm(p.Repo);
            _producerRows.Add((repo, p)); // PR6 Codex r3: snapshot the NORMALIZED repo per row, under THIS engine's mirrors — VersionGroups must never re-Norm at plan time (the static map follows the newest ctor)
            var foldKey = (repo, Pk(p.PackageId));
            if (claimedCaseFolded.TryGetValue(foldKey, out var priorSpelling) && priorSpelling != p.PackageId)
                throw new UaException($"malformed input producer-evidence.v0.json: producer claims '{priorSpelling}' and '{p.PackageId}' for one repo — case variants of one package id in the SAME sidecar are a typed conflict (merge deliberately via one spelling)");
            claimedCaseFolded[foldKey] = p.PackageId;
            var list = _produced.GetValueOrDefault(repo) ?? (_produced[repo] = new());
            if (!list.Contains(p.PackageId)) list.Add(p.PackageId);
            var repos = _producerRepos.GetValueOrDefault(Pk(p.PackageId)) ?? (_producerRepos[Pk(p.PackageId)] = new());
            if (!repos.Contains(repo)) repos.Add(repo);
            if (p.PublicationStatus is { } status)
            {
                // Absence makes no claim. Once explicit claims disagree, no later vote resolves them.
                if (_pubStatus.TryGetValue(foldKey, out var prior) && prior != status)
                    _publicationConflicts.Add(foldKey);
                _pubStatus[foldKey] = _publicationConflicts.Contains(foldKey) ? "unknown" : status;
            }
        }
        foreach (var kv in _produced) kv.Value.Sort(new NaturalComparer());
        if (_pendingFreshness is not null) // SPEC-019: applied AFTER mirrors load (Codex P2 r2); under BOTH the raw
        {                                // key (lockfile rows key RepoKey verbatim) and Norm (aliases + URL hosts resolve)
            foreach (var e in _pendingFreshness.Repos)
            {
                foreach (var key in new[] { e.Repo, Norm(e.Repo) })
                {
                    if (_depsFreshness.TryGetValue(key, out var prior) && prior != e.Freshness)
                        throw new UaException($"malformed input build-freshness.v0.json: '{e.Repo}' and an alias resolve to one repo with conflicting freshness ({prior} and {e.Freshness}) — the file contradicts itself"); // C10 r4: normalization must not turn conflicts into last-wins
                    _depsFreshness[key] = e.Freshness;
                }
            }
            _pendingFreshness = null;
        }
        foreach (var o in ow.Ownerships) _team[Norm(o.Repo)] = o.Team;
        // Declaration eligibility: only rows that establish membership are consumer evidence. A central
        // pin (derived) rides along only when a reference that cites it qualifies; everything else is
        // edit-site metadata. Fail-closed for files written before qualification existed (Eligibility.Of).
        foreach (var f in px.Facts) f.Repo = Norm(f.Repo);
        var citing = px.Facts.Where(f => Eligibility.IsConsumerEvidence(f, px.Source)).Select(f => (f.Repo, f.PackageId.ToLowerInvariant())).ToHashSet();
        foreach (var f in px.Facts)
        {
            f.Projects.Sort(StringComparer.Ordinal);
            var consumer = Eligibility.IsConsumerEvidence(f, px.Source)
                || (f.Format == "cpm" && Eligibility.Of(f, px.Source) == Eligibility.Derived && citing.Contains((f.Repo, f.PackageId.ToLowerInvariant())));
            (consumer ? (_facts.GetValueOrDefault(f.Repo) ?? (_facts[f.Repo] = new())) : (_unqualified.GetValueOrDefault(f.Repo) ?? (_unqualified[f.Repo] = new()))).Add(f);
        }
        // Rows from different sources stay separate on disk. What every reader sees is one row per site —
        // the row that states more at its own revision and target (contract §25); the rest are kept as
        // source rows. A repository whose rows were taken at more than one revision has no usable rows
        // until one snapshot is ingested: nothing is classified, drawn, scheduled or edited from it.
        bool IsConsumer(Fact f) => Eligibility.IsConsumerEvidence(f, px.Source)
            || (f.Format == "cpm" && Eligibility.Of(f, px.Source) == Eligibility.Derived && citing.Contains((f.Repo, f.PackageId.ToLowerInvariant())));
        foreach (var repo in _facts.Keys.Concat(_unqualified.Keys).Distinct(StringComparer.Ordinal).ToList())
        {
            var all = (_facts.GetValueOrDefault(repo) ?? new List<Fact>()).Concat(_unqualified.GetValueOrDefault(repo) ?? new List<Fact>()).ToList();
            _sourceRows[repo] = all;
            var revisions = all.Where(f => f.CommitSha is { Length: > 0 }).Select(f => f.CommitSha!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (revisions.Count > 1) _spanning[repo] = revisions;
            // the strongest row of a site decides the site, whichever list it arrived in; existing keys only, so enumeration order stays a function of identity
            all = revisions.Count > 1 ? new List<Fact>() : Eligibility.StrongestPerSite(all);
            var consumer = all.Where(IsConsumer).ToList();
            var metadata = all.Where(f => !IsConsumer(f)).ToList();
            if (consumer.Count > 0) _facts[repo] = consumer; else _facts.Remove(repo);
            if (metadata.Count > 0) _unqualified[repo] = metadata; else _unqualified.Remove(repo);
        }
        foreach (var kv in _unqualified) kv.Value.Sort((a, b) => string.CompareOrdinal(a.PackageId, b.PackageId) is var c && c != 0 ? c : string.CompareOrdinal(a.Path, b.Path));
        foreach (var kv in _facts) kv.Value.Sort((a, b) => string.CompareOrdinal(a.PackageId + "\0" + a.Path, b.PackageId + "\0" + b.Path));
        foreach (var r in px.ScanCoverage) { r.Repo = Norm(r.Repo); r.Gaps.Sort(StringComparer.Ordinal); }
        // Keep individual observations intact for the graph. Notes never determine completeness.
        foreach (var group in px.ScanCoverage.GroupBy(r => r.Repo))
        {
            var first = group.First();
            if (group.Count() == 1) { _coverage[group.Key] = first; continue; }
            var notes = group.SelectMany(r => r.Notes ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            _coverage[group.Key] = new ScanCoverage
            {
                Repo = group.Key,
                Status = group.All(r => r.Status == "complete") ? "complete" : "gaps",
                Gaps = group.SelectMany(r => r.Gaps).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                Notes = notes.Count == 0 ? null : notes
            };
        }
        // Insert in NORMALIZED-repo order: dict enumeration order is load-bearing (First() lookups in
        // BuildRepo), so it must be a function of identity, never repos[] file order (SPEC-008 §6.3).
        var duplicates = new List<string>();
        foreach (var lockRows in lockRepos.OrderBy(l => Norm(l.Repo), StringComparer.Ordinal))
        {
            lockRows.Repo = Norm(lockRows.Repo);
            if (_lockRows.ContainsKey(lockRows.Repo)) { duplicates.Add(lockRows.Repo); continue; } // alias spellings mapping to one identity (PR #11 C1/Q4)
            lockRows.Rows.Sort(Ingest.RowOrder); // SPEC-007 §8.1 canonical row order (v0: packageId-only — byte-identical)
            _lockRows[lockRows.Repo] = lockRows.Rows;
            _lockRepos.Add(lockRows);
        }
        if (duplicates.Count > 0)
            throw new UaException($"malformed input: duplicate lockfile repos[] entries after identity normalization ({string.Join(", ", duplicates.Distinct().OrderBy(d => d, StringComparer.Ordinal))}) — alias spellings of one repository must arrive as one merged entry, never two");
        // evidence-kind provenance (SPEC-007 §5.6): one lockfile file per input, so one version for all repos in it
        if (lockRepos.Count > 0)
            _lockKind = lockRepos[0].SchemaVersion switch { "lockfile-rows.v1" => "lockfile-rows.v1", "lockfile-rows.v2" => "lockfile-rows.v2", _ => "lockfile-rows.v0" };
        // dependency-graph v0 §13B: structure resolves through the same mirrors as every other repo
        // key, so it loads after them. LAST in the constructor and touched by no planner rule — it
        // is read-only evidence for `ua graph`, and every input above is normalized exactly as before.
        foreach (var r in structure?.Repos ?? new List<RepoStructureRepo>())
        {
            if (r is null) continue; // LoadEngine rejects null entries before an engine exists
            var sKey = Norm(r.Repo);
            if (_structure.ContainsKey(sKey)) throw new UaException($"malformed input repo-structure.v0.json: duplicate repos[] entries after identity normalization ('{sKey}') — alias spellings of one repository must arrive as one merged entry, never two");
            var sProjects = (r.Projects ?? new List<RepoStructureProject>()).Where(p => p is not null && !string.IsNullOrEmpty(p.Path))
                .GroupBy(p => p.Path, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal) // LoadEngine rejects a repeated path inside one repo; the GroupBy only keeps a hand-built engine total
                .Select(g => new RepoStructureProject { Path = g.Key, Tfms = g.SelectMany(p => p.Tfms ?? new List<string>()).Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList() }).ToList();
            _structure[sKey] = new RepoStructureRepo { Repo = sKey, Solutions = (r.Solutions ?? new List<string>()).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList(), Projects = sProjects };
        }
    }

    string Target => _c.PackageName;
    string PubStatusOf(string repo, string pkg) => _pubStatus.GetValueOrDefault((repo, Pk(pkg)), "unknown");
    bool PublicationGated(string repo, string pkg) =>
        PubStatusOf(repo, pkg) == "unpublished" || _publicationConflicts.Contains((repo, Pk(pkg)));
    Dictionary<string, List<char>> letters0 = new(); // set at plan start (BuildPlan)
    string OwnershipOf(string repo) => !_team.TryGetValue(repo, out var t) ? "unknown" : t == _ow.SelfTeamId ? "self" : "external";
    string TeamOf(string repo) => _team.GetValueOrDefault(repo, "?");
    List<string> ProducersOf(string pkg) { var l = _producerRepos.GetValueOrDefault(Pk(pkg), new List<string>()); l.Sort(StringComparer.Ordinal); return l; }
    string ProducerRepoOf(string pkg) => ProducersOf(pkg).FirstOrDefault() ?? "";
    List<Fact> FactsOf(string repo) => _facts.GetValueOrDefault(repo, new List<Fact>());
    internal List<Fact> ApplyFacts(string repo) => FactsOf(repo); // SPEC-009: ua apply reads the same evidence
    // ---- checkout binding (contract §24): the repositories the evidence describes, and the revision each was taken at ----
    IEnumerable<string> EvidenceRepos() => _sourceRows.Keys.Concat(_facts.Keys).Concat(_unqualified.Keys).Concat(_lockRows.Keys).Distinct(); // as ingested — a repository taken at several revisions is still named, and so is one only lock rows describe: it can be identified, and then refused for the revision it does not name
    internal string? RepoOfOrigin(string origin) => CheckoutBinding.RepoForOrigin(origin, EvidenceRepos());
    // The one evidence repository a snapshot descriptor names.
    internal string? RepoNamed(string repo)
    {
        var norm = Ingest.NormalizeRepoBasic(repo);
        var hits = EvidenceRepos().Where(r => string.Equals(Ingest.NormalizeRepoBasic(r), norm, StringComparison.Ordinal)).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }
    internal (string? Revision, string Why) EvidenceRevision(string repo)
    {
        var revisions = (_sourceRows.GetValueOrDefault(repo) ?? new List<Fact>()).Where(f => f.CommitSha is { Length: > 0 }).Select(f => f.CommitSha!)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (revisions.Count == 0) return (null, $"the evidence of {repo} names no revision: nothing in a checkout can be verified against it");
        if (revisions.Count > 1) return (null, $"the evidence of {repo} spans revisions {string.Join(", ", revisions.Select(Short))}: a checkout cannot be verified against both");
        return (revisions[0], "");
    }
    static string Short(string sha) => sha[..Math.Min(12, sha.Length)];
    internal bool ProducesTarget(string repo) => ProducersOf(Target).Contains(repo);
    List<LockRow> LockOf(string repo) => _spanning.ContainsKey(repo) ? new List<LockRow>() : _lockRows.GetValueOrDefault(repo, new List<LockRow>()); // lock rows say no revision of their own: for a repository taken at several they prove nothing either way
    // SPEC-019 §5.3: build-resolved rows participate in PROOF (rule-c affectedness, producer/consumer
    // edges, not-affected closure) only when fresh — stale/absent rows stay visible for suspicion
    // (touches) and findings (input observations) but prove nothing in either direction.
    bool DepsFresh(string repo) => _depsFreshness.GetValueOrDefault(repo) is "fresh" or "fresh-by-build";
    List<LockRow> LockProvable(string repo) => LockOf(repo).Where(r => r.Provenance is null || (DepsFresh(repo) && !string.IsNullOrEmpty(r.Provenance.ManifestSha256))).ToList(); // Baz r13/r14: incomplete provenance ({} shells, null hashes) is never proof and never crashes
    bool HasStaleDepsRow(string repo, HashSet<string> pkgs) => LockOf(repo).Any(r => r.Provenance is not null && !DepsFresh(repo) && pkgs.Contains(r.PackageId)); // SPEC-021 §2(b): callers pass the folded-key closure set
    List<string> ProducedOf(string repo) => _produced.GetValueOrDefault(repo, new List<string>());

    IEnumerable<string> ConsumersOf(string pkg)
    {
        foreach (var (repo, facts) in _facts) if (!_spanning.ContainsKey(repo) && facts.Any(f => PkgEq(f.PackageId, pkg))) yield return repo; // SPEC-021 §2(a)
        foreach (var (repo, rows) in _lockRows) if (LockProvable(repo).Any(r => PkgEq(r.PackageId, pkg) && r.Type == "direct")) yield return repo; // SPEC-019: provable rows only; SPEC-021 §2(a)
    }

    IEnumerable<string> AllRepos()
    {
        var all = new HashSet<string>(_produced.Keys.Concat(_facts.Keys).Concat(_unqualified.Keys).Concat(_team.Keys).Concat(_coverage.Keys).Concat(_producerRepos.Values.SelectMany(v => v))); // _unqualified: the repo surface is what was scanned — a repo whose every row is unqualified is still known, classified and reported
        foreach (var lf in _lockRepos) all.Add(lf.Repo);
        return all.OrderBy(r => r, StringComparer.Ordinal);
    }

    bool VersioningDiffers(string repo) => VersionGroups(repo).Count > 1;

    // (major, version, packages) groups from actual ProducedVersion values; dominant group first (largest, tie: lowest major)
    List<(string Major, string Version, List<string> Pkgs)> VersionGroups(string repo)
    {
        var entries = _producerRows.Where(x => x.Repo == repo && x.Entry.ProducedVersion is not null && ProducedOf(repo).Any(px => PkgEq(px, x.Entry.PackageId))); // PR6 r2/r3: the ctor-normalized snapshot — an aliased producer keeps its versioning evidence, and no plan-time Norm rides the STATIC mirror map
        var groups = entries.GroupBy(x => x.Entry.ProducedVersion!.Split('.')[0])
            .Select(g => (Major: g.Key, Version: g.Select(x => x.Entry.ProducedVersion!).OrderBy(v => v, StringComparer.Ordinal).First(), Pkgs: g.Select(x => x.Entry.PackageId).OrderBy(p2 => p2, new NaturalComparer()).ToList()))
            .OrderByDescending(g => g.Pkgs.Count).ThenBy(g => g.Major, StringComparer.Ordinal).ToList();
        return groups;
    }

    string VersioningNoteText(string repo)
    {
        var g = VersionGroups(repo);
        var dom = g[0]; var rest = g.Skip(1).ToList();
        var restText = string.Join("; ", rest.Select(x => $"{string.Join(",", x.Pkgs)} = independent {x.Version} line"));
        return $"ASSUMPTION FLAGGED: versioning evidence differs within this unit ({Range(dom.Pkgs)} = {dom.Major}.x; {restText}) — single-unit grouping is an assumption, not evidenced shared release";
    }

    string VersioningGapDetail(string repo)
    {
        var rest = VersionGroups(repo).Skip(1).ToList();
        var parts = rest.Select(x => $"{string.Join("/", x.Pkgs)} carry independent {x.Version} versioning").ToList();
        return $"{string.Join("; ", parts)}; per-package shared-release semantics unevidenced in V0 inputs (see wave 1 notes)";
    }

    // the produced package through which some consumer's lockfile evidences target flow
    string? CarrierPkg(string repo) => // C37 r12: corroboration honors the freshness gate — stale build output never corroborates
        ProducedOf(repo).FirstOrDefault(p2 => _lockRows.Any(kv => kv.Key != repo && LockProvable(kv.Key).Any(r => PkgEq(r.PackageId, Target) && PkgEq(r.Via, p2)))); // SPEC-021 §2(a): both predicates fold (Via is the lockfile's spelling of the parent — cross-source)

    static string Range(List<string> pkgs)
    {
        var sorted = pkgs.OrderBy(p2 => p2, new NaturalComparer()).ToList();
        return sorted.Count == 1 ? sorted[0] : $"{sorted.First()}..{sorted.Last()}";
    }

    sealed class NaturalComparer : IComparer<string>
    {
        public int Compare(string? a, string? b)
        {
            a ??= ""; b ??= "";
            int ia = 0, ib = 0;
            while (ia < a.Length && ib < b.Length)
            {
                if (char.IsDigit(a[ia]) && char.IsDigit(b[ib]))
                {
                    int sa = ia, sb = ib;
                    while (ia < a.Length && char.IsDigit(a[ia])) ia++;
                    while (ib < b.Length && char.IsDigit(b[ib])) ib++;
                    var da = a[sa..ia]; var db = b[sb..ib];
                    int cmp = da.Length != db.Length ? da.Length.CompareTo(db.Length) : string.CompareOrdinal(da, db); // overflow-safe: length then digits
                    if (cmp != 0) return cmp;
                }
                else { int cmp = char.ToLowerInvariant(a[ia]).CompareTo(char.ToLowerInvariant(b[ib])); if (cmp != 0) return cmp; ia++; ib++; }
            }
            return (a.Length - ia).CompareTo(b.Length - ib);
        }
    }

    public Plan BuildPlan()
    {
        if (!_hasDelta)
            throw new UaException("no delta in this fixture — ua plans ONE package upgrade at a time. Add input/delta.json (a 6-line file — see README 'Where the delta comes from'), bootstrap it with scan-estate --delta-package <id> --delta-old <v> --delta-new <v>, or generate candidates from feed truth with drift --emit-deltas <dir>. Registry, drift and audit do not need a delta.");
        var producers = ProducersOf(Target);
        bool externalTarget = _external.Contains(Target);
        bool contradiction = producers.Count >= 2;
        bool producerUnknown = producers.Count == 0 && !externalTarget;
        string? externalProducer = producers.Count == 1 && OwnershipOf(producers[0]) == "external" ? producers[0] : null;

        // ---- affected closure + rule letters (SPEC-003 §2) ----
        var letters = new Dictionary<string, List<char>>();
        letters0 = letters;
        void AddRule(string r, char l) { var list = letters.GetValueOrDefault(r) ?? (letters[r] = new()); if (!list.Contains(l)) list.Add(l); }
        var affected = new HashSet<string>();
        _dEdge.Clear(); // causative ripple edge per consumer (this plan's closure)
        foreach (var r in producers) { affected.Add(r); AddRule(r, 'a'); }
        foreach (var (repo, facts) in _facts.Where(kv => !_spanning.ContainsKey(kv.Key) && kv.Value.Any(f => PkgEq(f.PackageId, Target)))) { affected.Add(repo); AddRule(repo, 'b'); }
        foreach (var lf in _lockRepos.Where(l => LockProvable(l.Repo).Any(r => PkgEq(r.PackageId, Target) && r.Type == "transitive"))) { affected.Add(lf.Repo); AddRule(lf.Repo, 'c'); } // SPEC-019: freshness-gated — stale build output never schedules work; SPEC-021 §2(a)
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var repo in affected.OrderBy(r => r, StringComparer.Ordinal).ToList())
                foreach (var pkg in ProducedOf(repo).OrderBy(p2 => p2, StringComparer.Ordinal))
                    foreach (var consumer in ConsumersOf(pkg).OrderBy(c => c, StringComparer.Ordinal))
                    {
                        var edge = (repo, pkg);
                        if (!_dEdge.TryGetValue(consumer, out var prev) || string.CompareOrdinal(edge.Item1 + "\0" + edge.Item2, prev.Producer + "\0" + prev.Pkg) < 0)
                            _dEdge[consumer] = edge;
                        AddRule(consumer, 'd');
                        if (affected.Add(consumer)) changed = true;
                    }
        }

        // ---- dependency edges among affected repos: consumer -> (producer, pkg) ----
        string? ProducerInPlan(string pkg) => ProducersOf(pkg).FirstOrDefault(affected.Contains);
        var deps = new Dictionary<string, List<(string Repo, string Pkg)>>();
        foreach (var repo in affected)
        {
            var ds = new List<(string Repo, string Pkg)>();
            foreach (var f in FactsOf(repo)) { if (ProducerInPlan(f.PackageId) is { } pp && pp != repo) ds.Add((pp, f.PackageId)); }
            foreach (var row in LockProvable(repo).Where(r => r.Type == "direct")) { if (ProducerInPlan(row.PackageId) is { } pp && pp != repo) ds.Add((pp, row.PackageId)); }
            ds = ds.GroupBy(d => (d.Repo, Pk(d.Pkg))) // SPEC-007 §5.2 one edge per package, FOLDED (PR6 Baz r7): a fact and a case-variant lock row of one package are ONE edge
                   .Select(g => g.OrderBy(d => d.Pkg, StringComparer.Ordinal).First()) // deterministic spelling: ordinal-first of the group
                   .ToList();
            ds.Sort((x, y) => string.CompareOrdinal(x.Repo + "\0" + x.Pkg, y.Repo + "\0" + y.Pkg));
            if (ds.Count > 0) deps[repo] = ds;
        }

        // ---- affected packages + classification (before cycle handling: rev3 unknown visibility
        // applies to cycle-stop plans too — the stop must not hide unclassified repos) ----
        // SPEC-021 §2(b): the closure set carries FOLDED keys — a variant-spelled row/fact can never
        // be invisible to the not-affected proof (the round-1 blocker: a false safety claim).
        var affectedPkgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Target };
        foreach (var r in affected) foreach (var p2 in ProducedOf(r)) affectedPkgs.Add(p2);
        _affectedPkgsForReasons = affectedPkgs;

        var classification = new Dictionary<string, string>();
        foreach (var repo in AllRepos())
        {
            if (_spanning.ContainsKey(repo) && !producers.Contains(repo)) { classification[repo] = "unknown"; continue; } // taken at several revisions: which revision's rows describe it now, nothing says
            if (affected.Contains(repo)) { classification[repo] = "affected"; continue; }
            bool complete = _coverage.GetValueOrDefault(repo)?.Status == "complete";
            bool hasIndependentLockfile = LockOf(repo).Any(r => r.Provenance is null); // checked-in resolution truth
            bool hasLock = LockProvable(repo).Count > 0; // SPEC-019: a stale build-resolved closure proves nothing — only lockfile rows or FRESH deps.json rows can
            // Suspicion: facts + provable rows always; STALE deps rows only demote repos with NO independent
            // lockfile closure (C17 r5 / spec 19-5: a complete lockfile closure stands on its own — the
            // stale build row becomes an unactionable observation, never a demotion of checked-in proof)
            bool touches = FactsOf(repo).Any(f => affectedPkgs.Contains(f.PackageId))
                || LockProvable(repo).Any(r => affectedPkgs.Contains(r.PackageId))
                || (!hasIndependentLockfile && LockOf(repo).Any(r => r.Provenance is not null && !DepsFresh(repo) && affectedPkgs.Contains(r.PackageId)));
            classification[repo] = complete && hasLock && !touches ? "not-affected" : "unknown";
        }

        // ---- F-cyc: cycle among affected repos -> typed refusal ----
        var cycle = FindCycle(affected, deps);
        if (cycle is not null)
        {
            var cp = CyclePlan(cycle, affected, letters, classification);
            var cycleFindings = BuildFindings(); // findings are input observations (SPEC-007 §6): they surface even in a stop plan
            if (cycleFindings.Count > 0) cp.Uncertainty.Findings = cycleFindings;
            return cp;
        }

        var scheduled = affected.Where(r => OwnershipOf(r) != "unknown" && !IsArchived(r) && classification[r] != "unknown").ToHashSet(StringComparer.Ordinal);
        bool producerGated = contradiction || producerUnknown;

        // Root gate: own unpublished or disputed dependency, else inherited from deps.
        // Tracks (pkg, owner-producer) so an inherited gate is verified against the repo owning the status.
        var rootGate = new Dictionary<string, (string? Pkg, string? Owner)>();
        (string?, string?) RootGate(string repo)
        {
            if (rootGate.TryGetValue(repo, out var g)) return (g.Pkg, g.Owner);
            rootGate[repo] = (null, null); // guard while resolving
            var own = deps.GetValueOrDefault(repo, _noDeps)
                .Where(d => PublicationGated(d.Repo, d.Pkg))
                .OrderBy(d => d.Pkg, StringComparer.Ordinal).Select(d => (d.Pkg, d.Repo)).FirstOrDefault();
            if (own.Pkg is not null) { rootGate[repo] = own; return (own.Pkg, own.Repo); }
            // Scheduling controls wave placement, not publication evidence. An archived
            // or unowned intermediary still carries its upstream gate (cycle-checked above).
            foreach (var d in deps.GetValueOrDefault(repo, _noDeps).OrderBy(d => d.Repo, StringComparer.Ordinal))
            {
                var up = RootGate(d.Repo);
                if (up.Item1 is { } upPkg && up.Item2 is { } upOwn && PublicationGated(upOwn, upPkg))
                { rootGate[repo] = (upPkg, upOwn); return (upPkg, upOwn); }
            }
            return (rootGate[repo].Pkg, rootGate[repo].Owner);
        }

        string StatusOf(string repo) =>
            contradiction ? "provisional" :
            externalProducer is not null || producerUnknown ? "conditional" :
            RootGate(repo).Item1 is not null ? "conditional" : "ready";

        var depth = new Dictionary<string, int>();
        var inProgress = new HashSet<string>();
        int DepthOf(string repo)
        {
            if (depth.TryGetValue(repo, out var d)) return d;
            if (!inProgress.Add(repo)) throw new UaException($"internal: dependency cycle reached depth computation for {repo} without detection");
            // Unscheduled nodes have zero weight, not zero ancestry.
            var upstream = deps.GetValueOrDefault(repo, _noDeps).Select(edge => DepthOf(edge.Repo)).DefaultIfEmpty(0).Max();
            var result = upstream + (scheduled.Contains(repo) ? 1 : 0);
            inProgress.Remove(repo);
            return depth[repo] = result;
        }
        foreach (var r in scheduled) DepthOf(r);

        static int Rank(string s) => s switch { "ready" => 0, "conditional" => 1, _ => 2 };
        var groups = scheduled.GroupBy(r => (Rank(StatusOf(r)), DepthOf(r))).OrderBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2).ToList();

        const string cid = "C1";
        var waves = new List<PlanWave>();
        int idx = 1;
        foreach (var g in groups)
        {
            var w = new PlanWave { Index = idx++, Status = StatusOf(g.First()) };
            var prereqs = new List<(Prerequisite Rank, string Text)>();
            bool isClaimantWave = contradiction && g.All(r => producers.Contains(r));

            if (w.Status == "provisional") w.BlockedOn = cid;
            if (w.Status == "conditional")
            {
                var gOrd = g.OrderBy(r => r, StringComparer.Ordinal).ToList(); // SPEC-003 §4.2: g enumerates an unordered set — the named repo must be ordinal-first, never fact-file order (F-case permutation catch)
                if (externalProducer is not null) w.Condition = T6(TeamOf(externalProducer), Target, _c.NewVersion);
                else if (producerUnknown) w.Condition = T8(Target, gOrd.First(), _c.NewVersion);
                else
                {
                    var consumer = gOrd.First();
                    if (RootGate(consumer) is (string pub, string owner))
                        w.Condition = _publicationConflicts.Contains((owner, Pk(pub)))
                            ? $"resolve conflicting publicationStatus claims for {owner}/{pub} before {consumer} can be ready"
                            : T7(pub, consumer);
                }
            }

            if (externalTarget && w.Index == 1) prereqs.Add((Prerequisite.T5, T5(Target, _c.NewVersion)));
            if (externalProducer is not null) prereqs.Add((Prerequisite.T6a, T6a(Target, _c.NewVersion)));
            if (producerUnknown) prereqs.Add((Prerequisite.T8a, T8a(Target, _c.NewVersion)));
            if (contradiction && !isClaimantWave) prereqs.Add((Prerequisite.T9, T9(cid, Target, _c.NewVersion)));
            if (!contradiction)
            {
                var direct = g.SelectMany(r => deps.GetValueOrDefault(r, _noDeps)).ToList();
                var publication = new Dictionary<(string Repo, string Key), string>();
                void AddGate(string repo, string pkg)
                {
                    if (!PublicationGated(repo, pkg)) return;
                    var key = (repo, Pk(pkg));
                    if (!publication.TryGetValue(key, out var prior) || string.CompareOrdinal(pkg, prior) < 0)
                        publication[key] = pkg;
                }

                // Only direct edges choose ordinary release/rebuild prerequisites. Never
                // allow a carried gate to displace one of them, even for the same producer.
                foreach (var group in direct.GroupBy(d => d.Repo))
                {
                    var repo = group.Key;
                    if (repo == externalProducer) continue;
                    var consumed = group.Select(d => d.Pkg).Order(StringComparer.Ordinal).DistinctBy(Pk).ToList();
                    foreach (var pkg in consumed) AddGate(repo, pkg);
                    if (repo == producers.FirstOrDefault()) AddGate(repo, Target);
                    if (consumed.Any(pkg => PubStatusOf(repo, pkg) == "unpublished")) continue;
                    var ordinary = consumed.FirstOrDefault(pkg => !PublicationGated(repo, pkg));
                    if (ordinary is null) continue;
                    if (repo != producers.FirstOrDefault())
                        prereqs.Add((Prerequisite.T4, T4(repo, ordinary, Target, _c.NewVersion)));
                    else if (!PublicationGated(repo, Target))
                        prereqs.Add((Prerequisite.T1, T1(repo, Target, _c.NewVersion)));
                }

                // Traverse only the missing waves. A sibling can carry target-release
                // advice even on a ready wave; it does not create a direct target edge.
                var visited = new HashSet<string>();
                void CarryGates(string repo)
                {
                    if (scheduled.Contains(repo) || !visited.Add(repo)) return;
                    foreach (var edge in deps.GetValueOrDefault(repo, _noDeps))
                    {
                        if (edge.Repo != externalProducer)
                        {
                            AddGate(edge.Repo, edge.Pkg);
                            if (edge.Repo == producers.FirstOrDefault()) AddGate(edge.Repo, Target);
                        }
                        CarryGates(edge.Repo);
                    }
                }
                foreach (var edge in direct) CarryGates(edge.Repo);
                foreach (var (key, pkg) in publication)
                {
                    if (_publicationConflicts.Contains(key))
                        prereqs.Add((Prerequisite.T11a, $"reconcile conflicting publicationStatus claims for {key.Repo}/{pkg} in producer-evidence.v0 and verify publication"));
                    else
                        prereqs.Add((Prerequisite.T7a, T7a(key.Repo, pkg)));
                }
            }
            w.Prerequisites = prereqs.OrderBy(x => x.Rank).ThenBy(x => x.Text, StringComparer.Ordinal).Select(x => x.Text).ToList();

            foreach (var r in g.OrderBy(r => r, new NaturalComparer())) w.ReleaseUnits.Add(BuildUnit(r, producers, contradiction));
            waves.Add(w);
        }

        // ripple content-exposure notes (F1/F1b/F4b): unit's package flows to a lockfile-less
        // d-rule downstream; attach with the downstream's REAL wave index; skip unscheduled.
        var waveIndexOf = new Dictionary<string, int>();
        foreach (var w in waves) foreach (var u2 in w.ReleaseUnits) if (!waveIndexOf.ContainsKey(u2.Repo)) waveIndexOf[u2.Repo] = w.Index;
        foreach (var w in waves)
            foreach (var u2 in w.ReleaseUnits)
            {
                // archived prerequisite honesty: a scheduled unit whose dependency edge points at an
                // ARCHIVED producer cannot rely on that republication ever landing — the wave order is
                // sound, the campaign is not, and the plan must say so (operator: restore or fork)
                var archDep = deps.GetValueOrDefault(u2.Repo, _noDeps).Where(d => IsArchived(d.Repo) && affected.Contains(d.Repo))
                    .OrderBy(d => d.Repo, StringComparer.Ordinal).ThenBy(d => d.Pkg, StringComparer.Ordinal).FirstOrDefault();
                if (archDep.Repo is not null)
                    (u2.Notes ??= new List<string>()).Add($"prerequisite producer {archDep.Repo} (of {archDep.Pkg}) is ARCHIVED — it will never republish; this campaign needs operator action (restore or fork it) or the wave order is theoretical");
                if (producers.Contains(u2.Repo) && u2.Repo == producers.FirstOrDefault()) continue;
                var ds = _facts.Keys
                    .Where(r2 => r2 != u2.Repo && scheduled.Contains(r2) && waveIndexOf.ContainsKey(r2) && waveIndexOf[r2] > w.Index
                                 && !_lockRows.ContainsKey(r2) && DMaterial(r2)
                                 && FactsOf(r2).Any(f => u2.Packages.Any(p3 => PkgEq(p3, f.PackageId)))) // SPEC-021 §2(a): unit (sidecar) spellings vs fact spellings — cross-source
                    .OrderBy(r2 => r2, StringComparer.Ordinal).FirstOrDefault();
                if (ds is not null)
                {
                    // the ripple note REPLACES the unit's existing notes, but the archived-prerequisite
                    // warning added above must survive — it explains why this wave can never complete
                    // (review r4: the clear was erasing it from the report and exported packets)
                    var archivedNote = u2.Notes?.FirstOrDefault(n => n.StartsWith("prerequisite producer ", StringComparison.Ordinal));
                    (u2.Notes ??= new List<string>()).Clear();
                    if (archivedNote is not null) u2.Notes.Add(archivedNote);
                    u2.Notes.Add($"{ds} scheduled in wave {waveIndexOf[ds]} on the ripple obligation; its {Target} content-exposure stays a gap");
                }
            }

        // ---- repos[] order (§4.2) ----
        var firstWave = new Dictionary<string, (int rank, int idx)>();
        foreach (var w in waves) foreach (var u in w.ReleaseUnits) if (!firstWave.ContainsKey(u.Repo)) firstWave[u.Repo] = (Rank(w.Status), w.Index);
        var ordered = waves.SelectMany(w => w.ReleaseUnits.Select(u => u.Repo))
            .OrderBy(r => firstWave[r]).ThenBy(r => r, StringComparer.Ordinal).ToList();
        ordered.AddRange(affected.Where(r => !scheduled.Contains(r)).OrderBy(r => r, StringComparer.Ordinal));
        ordered.AddRange(AllRepos().Where(r => classification[r] == "unknown").OrderBy(r => r, StringComparer.Ordinal)); // SPEC-003 rev3: unknown repos are visible, never silently dropped (2026-10-08 real-estate finding)
        ordered.AddRange(AllRepos().Where(r => classification[r] == "not-affected").OrderBy(r => r, StringComparer.Ordinal));

        var plan = new Plan { Waves = waves, Uncertainty = new PlanUncertainty() };
        plan.Delta = new PlanDelta { PackageName = Target, Ecosystem = _c.Ecosystem, ChangeType = _c.ChangeType, OldVersion = _c.OldVersion, NewVersion = _c.NewVersion };
        plan.Repos = ordered.Select(r => BuildRepo(r, letters.GetValueOrDefault(r, new List<char>()), classification, producers, externalTarget, producerGated)).ToList();
        plan.Scope = BuildScope(); // SPEC-017 §5: null unless a scope input exists

        if (contradiction)
            plan.Uncertainty.Contradictions.Add(new PlanContradiction
            {
                Id = cid, Subject = $"{Target} producer",
                Claims = producers.Select(r => (r, Target)).ToList(),
                DownstreamProvisional = scheduled.Where(r => !producers.Contains(r)).OrderBy(r => r, StringComparer.Ordinal).ToList(),
            });
        plan.Uncertainty.Gaps.AddRange(BuildGaps(affected, producers, externalTarget, letters, deps));
        plan.Uncertainty.Gaps.Sort((a, b) => string.CompareOrdinal(a.Subject, b.Subject));
        var findings = BuildFindings();
        if (findings.Count > 0) plan.Uncertainty.Findings = findings; // SPEC-007 §6: emitted only when non-empty
        return plan;
    }

    // ---------------- F-cyc ----------------

    // Full DFS (white/grey/black) over every dependency edge; deterministic ordinal order.
    // Returns repo/package alternation rotated to start at the delta-target producer when present.
    List<string>? FindCycle(HashSet<string> affected, Dictionary<string, List<(string Repo, string Pkg)>> deps)
    {
        var color = new Dictionary<string, int>(); // 0 white, 1 grey, 2 black
        var stack = new List<(string Repo, string? Pkg)>();
        List<(string Repo, string? Pkg)>? cycleEdges = null;
        bool Dfs(string node)
        {
            color[node] = 1; stack.Add((node, null));
            foreach (var d in deps.GetValueOrDefault(node, _noDeps).OrderBy(d => d.Repo, StringComparer.Ordinal).ThenBy(d => d.Pkg, StringComparer.Ordinal))
            {
                if (!affected.Contains(d.Repo)) continue;
                // hop label: a package NODE produces that d.Repo consumes (deps[d.Repo] where Repo == node),
                // so the path reads producer -> produced package -> consumer, matching the golden alternation
                var hopPkg = deps.GetValueOrDefault(d.Repo, _noDeps).Where(x => x.Repo == node).Select(x => x.Pkg)
                    .OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault() ?? d.Pkg;
                stack.Add((d.Repo, hopPkg));
                if (color.GetValueOrDefault(d.Repo, 0) == 1) { cycleEdges = stack.Skip(stack.FindIndex(e => e.Repo == d.Repo)).ToList(); return true; }
                if (color.GetValueOrDefault(d.Repo, 0) == 0 && Dfs(d.Repo)) return true;
                stack.RemoveAt(stack.Count - 1);
            }
            color[node] = 2; stack.RemoveAt(stack.Count - 1);
            return false;
        }
        foreach (var start in affected.OrderBy(r => r, StringComparer.Ordinal))
            if (color.GetValueOrDefault(start, 0) == 0 && Dfs(start)) break;
        if (cycleEdges is null) return null;
        // DFS walked consumer->producer; the path narrates producer->consumer, so reverse the repo cycle
        var cycleRepos = cycleEdges.Where(e => e.Pkg is null).Select(e => e.Repo).ToList();
        cycleRepos.Reverse();
        var tp = ProducersOf(Target).FirstOrDefault(cycleRepos.Contains);
        while (tp is not null && cycleRepos[0] != tp) { cycleRepos.Add(cycleRepos[0]); cycleRepos.RemoveAt(0); }
        var full = new List<string>();
        for (int k = 0; k < cycleRepos.Count; k++)
        {
            var a = cycleRepos[k];
            var b = cycleRepos[(k + 1) % cycleRepos.Count];
            full.Add(a);
            full.Add(deps.GetValueOrDefault(b, _noDeps).Where(d => d.Repo == a).Select(d => d.Pkg).OrderBy(x => x, StringComparer.Ordinal).First());
        }
        full.Add(full[0]);
        return full;
    }

    Plan CyclePlan(List<string> path, HashSet<string> affected, Dictionary<string, List<char>> letters, Dictionary<string, string> classification)
    {
        string cycleId = "CYC-1";
        var participants = new HashSet<string>(path.Where((_, i) => i % 2 == 0));
        var p = new Plan
        {
            Delta = new PlanDelta { PackageName = Target, Ecosystem = _c.Ecosystem, ChangeType = _c.ChangeType, OldVersion = _c.OldVersion, NewVersion = _c.NewVersion },
            Scope = BuildScope(), // SPEC-017 §5: stop plans tell the whole truth too (rev3 corollary parity)
            Stop = new PlanStop
            {
                Reason = "CYCLE_DETECTED",
                Detail = CycleDetail(path),
                CyclePath = path,
            }
        };
        foreach (var repo in affected.OrderBy(r => r, StringComparer.Ordinal))
        {
            var e = new PlanRepo { Repo = repo, Classification = "affected", Ownership = OwnershipOf(repo), ActionType = "unknown", Confidence = ("declared", 1) };
            var cycleNotes = _coverage.GetValueOrDefault(repo)?.Notes;
            if (cycleNotes is { Count: > 0 }) e.ScanNotes = cycleNotes.OrderBy(n => n, StringComparer.Ordinal).ToList(); // SPEC-015 parity with BuildRepo
            if (participants.Contains(repo))
            {
                var idx = path.IndexOf(repo);
                var nextRepo = path[(idx + 2) % (path.Count - 1)];
                var pkgOut = ProducedOf(repo).FirstOrDefault(pp => path.Contains(pp)) ?? ProducedOf(repo).OrderBy(pp => pp, new NaturalComparer()).FirstOrDefault() ?? "?";
                var facts = FactsOf(repo);
                if (letters.GetValueOrDefault(repo, new List<char>()).Contains('a') && facts.Count > 0)
                {
                    var consumedPkg = facts.Where(f => !PkgEq(f.PackageId, Target)).Select(f => f.PackageId).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault() ?? facts[0].PackageId; // SPEC-021 §2(a): "not the target" folds too
                    e.Reasons.Add($"produces {Target} (delta target); also consumes {consumedPkg} produced by {ProducerRepoOf(consumedPkg)} — participant in release cycle {cycleId}");
                }
                else if (facts.Count > 0)
                {
                    var consumesPkg = facts.Select(f => f.PackageId).OrderBy(x => x, StringComparer.Ordinal).First();
                    e.Reasons.Add($"consumes {consumesPkg} and produces {pkgOut} consumed by {nextRepo} — participant in release cycle {cycleId}");
                }
                else
                    e.Reasons.Add($"produces {pkgOut} consumed within release cycle {cycleId}");
                e.EvidenceKinds = new List<string> { "package-evidence.v0", "producer-evidence.v0" };
            }
            else
            {
                e.Reasons.Add($"affected by the delta but blocked behind release cycle {cycleId}; no order is emitted while the cycle stands");
                e.EvidenceKinds = letters.GetValueOrDefault(repo, new List<char>()).Contains('a')
                    ? new List<string> { "producer-evidence.v0" } : new List<string> { "package-evidence.v0" };
            }
            p.Repos.Add(e);
        }
        // SPEC-003 rev3: a stopped plan still tells the whole truth — classification-unknown
        // repos are visible here too, never hidden behind the cycle refusal
        foreach (var repo in AllRepos().Where(r => classification.GetValueOrDefault(r) == "unknown").OrderBy(r => r, StringComparer.Ordinal))
        {
            var e = new PlanRepo
            {
                Repo = repo,
                Classification = "unknown",
                Ownership = OwnershipOf(repo),
                ActionType = "unknown",
                Reasons = new List<string> { "classification unknown: coverage gaps or unresolved exposure — never not-affected without positive evidence" },
                EvidenceKinds = new List<string> { "package-evidence.v0" },
                Confidence = ("declared", 1),
            };
            var cycleNotesU = _coverage.GetValueOrDefault(repo)?.Notes;
            if (cycleNotesU is { Count: > 0 }) e.ScanNotes = cycleNotesU.OrderBy(n => n, StringComparer.Ordinal).ToList(); // SPEC-015 parity with BuildRepo (Baz round-2)
            p.Repos.Add(e);
        }
        return p;
    }

    static string CycleDetail(List<string> path)
    {
        // path alternates repo, package, repo, ..., back to start; describe every hop.
        var hops = new List<string>();
        for (int i = 0; i + 2 < path.Count + 1 && i + 2 <= path.Count; i += 2)
        {
            var from = path[i]; var pkg = path[i + 1]; var to = path[(i + 2) % path.Count];
            hops.Add($"{from} produces {pkg} consumed by {to}");
        }
        var joined = string.Join(", while ", hops);
        return $"repo-level release cycle detected: {joined}. V0 detects and refuses: no wave order is emitted. Bootstrap/intermediate-version resolution is a human-reviewed decision (SPEC-003).";
    }

    // ---------------- units ----------------

    PlanUnit BuildUnit(string repo, List<string> producers, bool contradiction)
    {
        var u = new PlanUnit { Repo = repo, Packages = ProducedOf(repo).OrderBy(p2 => p2, new NaturalComparer()).ToList() };
        bool isProducerRepo = producers.Contains(repo);
        bool hasPubMap = u.Packages.Any(p2 => _pubStatus.ContainsKey((repo, Pk(p2)))); // SPEC-021 §2(c): folded keys
        if (isProducerRepo && contradiction) u.Notes = new List<string> { $"candidate producer — provisional pending C1 resolution" };
        else if (OwnershipOf(repo) == "external") u.Notes = new List<string> { "external — request/await" };
        else if (hasPubMap) u.Notes = new List<string> { "current publication state cited from producer-evidence.v0 (fixture-declared)" };
        else if (VersioningDiffers(repo))
        {
            u.Notes = new List<string>
            {
                VersioningNoteText(repo),
                "changing the unit later is a deliberate golden-file change"
            };
        }
        else if (u.Packages.Count > 1) u.Notes = new List<string> { "shared compilation observed; shared-release NOT evidenced (no publication/versioning evidence per package)" };
        else if (_coverage.GetValueOrDefault(repo)?.Status == "gaps" && FactsOf(repo).Any(f => PkgEq(f.PackageId, Target))) // SPEC-021
        {
            var gap = (_coverage[repo].Gaps.FirstOrDefault() ?? "").Split(" not scanned")[0];
            var lastSeg = gap.Contains('/') ? gap[(gap.LastIndexOf('/') + 1)..] : gap;
            if (FactsOf(repo).FirstOrDefault(f => PkgEq(f.PackageId, Target))?.Format == "packages.config")
                u.Notes = new List<string> { $"packages.config consumer — edit path is packages.config; unscanned {lastSeg} area may surface additional work (tracked as a gap)" };
            else
                u.Notes = new List<string> { "scheduled on the observed edge; unscanned area may surface additional work — tracked as a gap, not a blocker" };
        }
        else if (FactsOf(repo).FirstOrDefault(f => PkgEq(f.PackageId, Target))?.Format == "packages.config")
            u.Notes = new List<string> { "packages.config consumer — edit path is packages.config, not PackageReference" };
        else if (FactsOf(repo).FirstOrDefault(f => PkgEq(f.PackageId, Target))?.Format == "cpm")
        {
            static string Bare(string p2) => p2.Contains('/') ? p2[(p2.LastIndexOf('/') + 1)..] : p2;
            var fs = FactsOf(repo);
            var central = fs.FirstOrDefault(f => f.ConstraintSource == "Directory.Packages.props");
            var ov = fs.FirstOrDefault(f => f.ConstraintSource == "VersionOverride");
            var parts = new List<string>();
            if (central is not null) parts.Add($"{Bare(central.Path)} (central, fans out to {string.Join("/", central.Projects.Select(Bare))})");
            if (ov is not null) parts.Add($"{ov.Projects.Select(Bare).FirstOrDefault()} VersionOverride (separate visible pin — not hidden by the central version)");
            u.Notes = new List<string> { $"edit sites: {string.Join(" AND ", parts)}" };
        }
        if (hasPubMap)
        {
            u.PublicationStatus = new SortedDictionary<string, string>(new NaturalComparer());
            foreach (var p2 in u.Packages.Where(p2 => _pubStatus.ContainsKey((repo, Pk(p2))))) u.PublicationStatus[p2] = _pubStatus[(repo, Pk(p2))];
        }
        return u;
    }

    // ---------------- repo entries ----------------

    PlanRepo BuildRepo(string repo, List<char> ruleLettersRaw, Dictionary<string, string> classification, List<string> producers, bool externalTarget, bool producerGated)
    {
        var e = new PlanRepo { Repo = repo, Classification = classification[repo], Ownership = OwnershipOf(repo) };
        var archivedTerminal = false; // set when archived-excluded is chosen: later chains must not overwrite it
        var covNotes = _coverage.GetValueOrDefault(repo)?.Notes;
        if (covNotes is { Count: > 0 }) e.ScanNotes = covNotes.OrderBy(n => n, StringComparer.Ordinal).ToList(); // SPEC-015: notes ride the plan, order-canonicalized (input-permutation stability)
        var letters = ruleLettersRaw.OrderBy(x => "abcd".IndexOf(x)).ToList();
        var kinds = new List<string>();
        string rung = "declared"; int corroboration = 1;
        var facts = FactsOf(repo);
        var bFact = facts.FirstOrDefault(f => PkgEq(f.PackageId, Target)); // SPEC-021 §2(a): ordinal-first across spellings (facts pre-sorted by PackageId ordinal — deterministic)

        if (e.Classification == "not-affected")
        {
            e.ActionType = "none";
            var provable = LockProvable(repo);
            var lockRows = provable.Where(r => r.Provenance is null).Select(r => $"{r.PackageId} {r.Type}").Distinct().ToList();
            var depsRows = provable.Where(r => r.Provenance is not null).Select(r => $"{r.PackageId} {r.Type}").Distinct().ToList();
            // SPEC-007 §5.4: multi-row closure enumerates distinct (packageId, type) pairs.
            // SPEC-019 §5.3: lockfile-only closures stay BYTE-IDENTICAL to the pre-019 text (Q1/Q2 ride only
            // when build-resolved rows participated); mixed closures name both evidence kinds.
            if (depsRows.Count == 0)
            {
                e.Reasons.Add($"positive evidence: complete scan coverage AND {repo}'s own lockfile closure ({string.Join(", ", lockRows)}, no {Target} row) — transitive exposure ruled out by lockfile evidence, not by absence-of-match");
            }
            else
            {
                var fresh = _depsFreshness.GetValueOrDefault(repo) == "fresh-by-build" ? "fresh-by-build (built at the scanned commit)" : "fresh";
                var closureText = lockRows.Count > 0
                    ? $"lockfile closure ({string.Join(", ", lockRows)}) and build-resolved closure ({string.Join(", ", depsRows)})"
                    : $"build-resolved closure ({string.Join(", ", depsRows)}, no {Target} row)";
                e.Reasons.Add($"positive evidence: complete scan coverage AND {repo}'s own {closureText} — transitive exposure ruled out, closure evidenced by build output (deps.json), freshness: {fresh}");
            }
            kinds.AddRange(new[] { "package-evidence.v0", _lockKind, "scan-coverage" });
            corroboration = 2;
            e.EvidenceKinds = OrderKinds(kinds); e.Confidence = (rung, corroboration);
            return e;
        }
        if (e.Classification == "unknown")
        {
            e.ActionType = "unknown";
            // SPEC-019 §5.3: a stale build-resolved closure names both sides (HEAD commit vs build) —
            // it can neither prove exposure (no rule-c edge) nor safety (no closure credit)
            if (_depsFreshness.GetValueOrDefault(repo) == "stale" && LockOf(repo).Any(r => r.Provenance is not null)) // C21 r7: the predates-commit claim requires a RECORDED stale verdict — absence/none is uncertainty, never a timestamp claim
                e.Reasons.Add("build evidence stale: deps.json closure predates the current commit — neither exposure nor safety can be proven from it");
            e.Reasons.Add("classification unknown: coverage gaps or unresolved exposure — never not-affected without positive evidence");
            kinds.Add("package-evidence.v0");
            e.EvidenceKinds = OrderKinds(kinds); e.Confidence = (rung, corroboration);
            return e;
        }

        // affected
        bool isProducer = letters.Contains('a');
        string? carrier = CarrierPkg(repo);
        bool carrierCorroborated = carrier is not null && !externalTarget;

        bool dMat = DMaterial(repo);
        if (isProducer) { kinds.Add("producer-evidence.v0"); rung = "fixture-declared"; }
        if (letters.Any(l => l is 'b' or 'c') || dMat) kinds.Add("package-evidence.v0");
        if (letters.Contains('c')) kinds.Add(_lockKind);
        if (dMat) kinds.Add("producer-evidence.v0");
        if (carrierCorroborated) { kinds.Add(_lockKind); kinds.Add("producer-evidence.v0"); }
        if (carrierCorroborated) corroboration = 2;
        if (carrier is not null) kinds.Add("producer-evidence.v0");

        var bFormat = bFact?.Format ?? "packagereference";
        foreach (var l in letters)
        {
            switch (l)
            {
                case 'a':
                    var pkgs = ProducedOf(repo);
                    if (VersioningDiffers(repo)) e.Reasons.Add($"produces {Target} (delta target); release unit {repo} = {Range(pkgs)} (one unit, assumption flagged)");
                    else if (pkgs.Any(p2 => _pubStatus.ContainsKey((repo, Pk(p2))))) e.Reasons.Add($"produces {Target} (delta target); unit = {Range(pkgs)}, basis assumed-same-repo");
                    else if (pkgs.Count > 1) e.Reasons.Add($"produces {Target} (delta target) via producer-evidence.v0; release unit {repo} = {Range(pkgs)}");
                    else if (e.Ownership == "external") e.Reasons.Add($"produces {Target} (delta target) via producer-evidence.v0");
                    else e.Reasons.Add($"produces {Target} (delta target)");
                    break;
                case 'b':
                    if (bFormat == "cpm")
                    {
                        static string Bare(string p2) => p2.Contains('/') ? p2[(p2.LastIndexOf('/') + 1)..] : p2;
                        var central = facts.FirstOrDefault(f => f.ConstraintSource == "Directory.Packages.props");
                        if (central is not null)
                            e.Reasons.Add($"central package management: single pin edit in {central.Path} fans out to {string.Join(" + ", central.Projects.Select(Bare))}");
                        var ov = facts.FirstOrDefault(f => f.ConstraintSource == "VersionOverride");
                        if (ov is not null)
                            e.Reasons.Add($"{ov.Projects.Select(Bare).FirstOrDefault() ?? "project"} carries an explicit VersionOverride pinning {Target} = {ov.DeclaredConstraint} ({ov.Path}) — the override is visible and must be updated or consciously kept");
                    }
                    else if (bFormat == "packages.config")
                        e.Reasons.Add($"packages.config reference to {Target} ({bFact!.Path}{(bFact.Tfm is not null ? $", {bFact.Tfm}" : "")}) — legacy format ingested as a first-class edge");
                    else if (externalTarget && facts.Count == 1 && carrier is not null)
                        e.Reasons.Add($"direct reference to {Target} ({bFact!.Path}); produces {carrier} — bump + republish flows the update");
                    else if (!externalTarget && carrier is not null)
                    {
                        // Baz r13: the corroborator and its evidence KIND come from the gated rows —
                        // a stale deps.json row never corroborates, and a deps.json corroborator says so
                        var corrKv = _lockRows.First(kv => LockProvable(kv.Key).Any(r => PkgEq(r.PackageId, Target) && PkgEq(r.Via, carrier))); // SPEC-021: both predicates fold
                        var corrRow = LockProvable(corrKv.Key).First(r => PkgEq(r.PackageId, Target) && PkgEq(r.Via, carrier));
                        var corrBasis = corrRow.Provenance is null ? "lockfile" : "build output (deps.json)";
                        e.Reasons.Add($"direct reference to {Target} on the producer side ({bFact!.Path}); produces {carrier} — {corrKv.Key}'s {corrBasis} corroborates that {carrier}'s closure carries {Target} (transitive via {carrier})");
                    }
                    else if (facts.Any(f => !PkgEq(f.PackageId, Target)))
                        e.Reasons.Add($"direct references to {string.Join(" and ", facts.Select(f => f.PackageId).Distinct().OrderBy(p2 => p2))}; the delta targets {Target}");
                    else
                        e.Reasons.Add($"direct reference to {Target} ({bFact!.Path})");
                    break;
                case 'c':
                    // SPEC-007 §5.3: rule (c) is established by a transitive row; narrate THAT row's
                    // evidence — never a direct row's absent via (mixed-relation case, F11).
                    var cRow = LockProvable(repo).FirstOrDefault(r => PkgEq(r.PackageId, Target) && r.Type == "transitive")
                               ?? LockProvable(repo).First(r => PkgEq(r.PackageId, Target));
                    var via = cRow.Via;
                    // C39 r12: a deps.json row is build output, never checked-in resolution truth — say so
                    var cBasis = cRow.Provenance is null ? "lockfile"
                        : $"build output (deps.json), freshness: {(_depsFreshness.GetValueOrDefault(repo) == "fresh-by-build" ? "fresh-by-build (built at the scanned commit)" : "fresh")}";
                    var direct = via is not null
                        ? (LockOf(repo).FirstOrDefault(r => PkgEq(r.PackageId, via) && r.Type == "direct") is { } vp ? vp.PackageId : null) // SPEC-021 (PR6 Baz r1): the direct parent may spell the id differently than the transitive row's Via
                        : null;
                    if (via is null)
                        e.Reasons.Add($"transitive exposure to {Target} evidenced by {repo}'s {cBasis} rows (parent not evidenced — dependencyNames absent or exceeded 256 chars)");
                    else if (externalTarget)
                        e.Reasons.Add($"transitive path {repo} -> {direct ?? via} -> {Target} evidenced by {repo}'s {cBasis} rows ({Target} transitive via {direct ?? via})");
                    else
                        e.Reasons.Add($"transitive path {repo} -> {via} -> {Target} reconstructed from {repo}'s own {cBasis} ({direct ?? via} direct; {Target} transitive via {via})");
                    break;
                case 'd':
                    if (!dMat) break;
                    var producer2 = producers.FirstOrDefault();
                    var depPkg = depsForD(repo);
                    if (depPkg.producer == producer2 && producer2 is not null)
                        e.Reasons.Add($"direct reference to {depPkg.pkg} (same release unit as the delta target — unit-level republish affects {depPkg.pkg} consumers)");
                    else
                        e.Reasons.Add($"consumes {depPkg.pkg} produced by {depPkg.producer}; {depPkg.producer} is affected — unit ripple: {repo} must rebuild/bump to consume the republished {depPkg.pkg}");
                    break;
            }
        }
        // content-exposure reason for lockfile-less ripple consumers (F1/F1b/F4b R3)
        if (dMat && !_lockRows.ContainsKey(repo) && !letters.Contains('c') && depsForD(repo).producer != producers.FirstOrDefault())
            e.Reasons.Add($"transitive CONTENT exposure to {Target} via {depsForD(repo).pkg} remains UNKNOWN (no lockfile) — recorded as a gap, never as not-affected");

        // qualifiers
        if (IsArchived(repo))
        {
            // live finding 2026-10-22: an archived consumer was scheduled in a wave with an executable
            // pin edit — impossible work. Archived repos keep their classification and evidence rows but
            // never receive wave work; the operator decides (restore, fork, or leave pinned forever).
            e.Reasons.Insert(0, $"ARCHIVED (operator annotation archived.v0) — this remote cannot take PRs, so no wave work is scheduled; classification and evidence are unchanged; the pin edit is an operator decision (restore, fork, or leave pinned)");
            e.ActionType = "archived-excluded";
            archivedTerminal = true; // the chains below must not overwrite archived-excluded with
                                     // external-request-await/unknown (review) — ownership of an
                                     // un-PR-able remote is context, not a scheduled action
        }
        else if (contradiction0(producers) && isProducer)
        {
            int claimIdx = producers.IndexOf(repo);
            e.Reasons.Insert(0, claimIdx == 0
                ? $"producer claim for {Target} (claim A of contradiction C1) — BOTH claims retained; neither outranks the other for scheduling"
                : $"producer claim for {Target} (claim B of contradiction C1) — BOTH claims retained");
            e.Reasons.RemoveAll(r => r.StartsWith("produces "));
            e.ActionType = "unknown";
        }
        if (archivedTerminal)
        {
            // ownership of an un-PR-able remote is context, not a scheduled action — keep archived-excluded
        }
        else if (e.Ownership == "external")
        {
            e.Reasons.Add($"ownership.v0 declares {repo} = {TeamOf(repo)} (external to {_ow.SelfTeamId}): rendered as coordination, NOT executable work for our team");
            kinds.Add("ownership.v0");
            e.ActionType = "external-request-await";
        }
        else if (e.Ownership == "unknown")
        {
            e.Reasons.Add($"repo ABSENT from ownership.v0 — ownership unknown, never assumed ours; coordination target unidentified, so no executable action is scheduled");
            e.ActionType = "unknown";
        }
        else if (producerGated && !isProducer)
        {
            if (producers.Count == 0)
            {
                var bIdx = e.Reasons.FindIndex(r => r.StartsWith("direct reference to"));
                if (bIdx >= 0) e.Reasons[bIdx] += " — affected-ness is consumer-side and fully evidenced";
                e.Reasons.Add($"no producer wave possible: producer of {Target} unknown");
                if (e.Reasons.Count > 1 && e.Reasons[0].StartsWith("direct reference")) e.Reasons[0] = e.Reasons[0].Replace("direct reference to", "direct reference to"); // F3a keeps both reasons
                e.ActionType = "unknown";
            }
            else
            {
                e.Reasons.Add($"downstream of a CONTRADICTED producer — appears only in a provisional wave blocked on C1; no firm prerequisite on either claim");
                e.ActionType = "unknown";
            }
        }
        else if (e.ActionType == "") e.ActionType = "executable";

        // coverage-gap qualifier replaces the plain b-reason with the OBSERVED form
        var cov = _coverage.GetValueOrDefault(repo);
        if (cov?.Status == "gaps" && bFact is not null)
        {
            e.Reasons.RemoveAll(r => r.StartsWith("direct reference to") || r.StartsWith("packages.config reference to"));
            var gap = cov.Gaps.FirstOrDefault() ?? "unscanned area";
            if (bFact.Format == "packages.config")
            {
                var shortGap = gap.Contains(" not scanned") ? gap[..gap.IndexOf(" not scanned")] : gap;
                e.Reasons.Insert(0, $"OBSERVED packages.config reference to {Target} ({bFact.Path}) — observed edge is positive evidence of affected-ness; coverage gaps ({shortGap}) qualify additional unknown work, they do not erase the observed edge");
            }
            else
                e.Reasons.Insert(0, $"OBSERVED direct reference to {Target} ({bFact.Path}) — an observed reference is positive evidence of affected-ness; coverage gaps qualify HOW MUCH work is uncertain, they do not erase the observed edge");
            kinds.Add("scan-coverage");
        }
        else if (e.Ownership == "unknown" && bFact is not null)
        {
            e.Reasons.RemoveAll(r => r.StartsWith("direct reference to") || r.StartsWith("packages.config reference to"));
            e.Reasons.Insert(0, $"OBSERVED direct reference to {Target} ({bFact.Path})");
        }
        if (externalTarget && letters.Contains('b'))
            e.Reasons.Add($"{Target} attribution: DECLARED external via producer-evidence.v0 externalPackages (evidence-backed, not inferred from producer absence — absence alone means unknown, per F3a)");

        e.EvidenceKinds = OrderKinds(kinds);
        e.Confidence = (rung, corroboration);
        return e;
    }

    static bool contradiction0(List<string> producers) => producers.Count >= 2;

    (string producer, string pkg) depsForD(string repo) =>
        _dEdge.TryGetValue(repo, out var e) ? (e.Producer, e.Pkg) : ("?", "?");
    // d is "material" (emitted) only when the causative edge is NOT the target package itself
    // (a b/c reason already covers consuming the target; goldens show no doubled reason there)
    bool DMaterial(string repo)
    {
        var l = letters0.GetValueOrDefault(repo, new List<char>());
        return l.Contains('d') && !l.Contains('a') && !l.Contains('b') && !l.Contains('c');
    }

    static List<string> OrderKinds(List<string> kinds)
    {
        var order = new[] { "package-evidence.v0", "producer-evidence.v0", "lockfile-rows.v0", "lockfile-rows.v1", "lockfile-rows.v2", "ownership.v0", "scan-coverage" };
        return kinds.Distinct().OrderBy(k => Array.IndexOf(order, k)).ToList();
    }

    List<PlanGap> BuildGaps(HashSet<string> affected, List<string> producers, bool externalTarget, Dictionary<string, List<char>> letters, Dictionary<string, List<(string Repo, string Pkg)>> deps)
    {
        var gaps = new List<PlanGap>();
        // SPEC-012 §2.3: coverage gaps also surface for lockfile-evidenced (rule-c) repos — a FailedOrPartial
        // scan of a repo affected purely via its lockfile must not be invisible in the plan (G2).
        foreach (var (repo, cov) in _coverage.Where(kv => kv.Value.Status == "gaps"
                     && letters.GetValueOrDefault(kv.Key, new List<char>()).Contains('c')
                     && !FactsOf(kv.Key).Any(f => PkgEq(f.PackageId, Target))) // rule-b repos keep their existing path; SPEC-021
                     .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            gaps.Add(new PlanGap { Subject = $"{repo} coverage (lockfile-evidenced)", Detail = $"scan gaps on {cov.Gaps.FirstOrDefault() ?? "unscanned area"} — {repo} is affected via lockfile-evidenced transitive exposure; the gaps qualify how much additional work is unknown, they do not erase the evidenced exposure" });
        }
        foreach (var (repo, cov) in _coverage.Where(kv => kv.Value.Status == "gaps" && FactsOf(kv.Key).Any(f => PkgEq(f.PackageId, Target))).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var gap = cov.Gaps.FirstOrDefault() ?? "unscanned area";
            var fact = FactsOf(repo).First(f => PkgEq(f.PackageId, Target));
            if (fact.Format == "packages.config")
            {
                var shortGap = gap.Contains(" not scanned") ? gap[..gap.IndexOf(" not scanned")] + " not scanned" : gap;
                gaps.Add(new PlanGap { Subject = $"{repo} coverage", Detail = $"{shortGap} — {repo} still affected and scheduled on its observed edge; additional edges/work in the unscanned area remain unknown" });
            }
            else
                gaps.Add(new PlanGap { Subject = $"{repo} coverage", Detail = $"scan gaps on {gap.Replace(" not scanned", "")} — {repo} still affected (observed edge) and scheduled; additional edges/work in the unscanned area remain unknown" });
        }
        // content-exposure gaps: lockfile-less unit-ripple consumers whose dependency's
        // producer is NOT the target producer (F1/F1b/F4b R3; F8 R10 exempt — its dep IS the target unit)
        foreach (var repo in affected.Where(r2 => DMaterial(r2) && !_lockRows.ContainsKey(r2)).OrderBy(r2 => r2, StringComparer.Ordinal))
        {
            var dep = depsForD(repo);
            if (dep.producer == producers.FirstOrDefault()) continue;
            gaps.Add(new PlanGap { Subject = $"{repo} content exposure", Detail = $"no lockfile-rows for {repo}; whether {Target} itself flows into {repo} via {dep.pkg} is unresolved — ripple obligation stands (affected), content exposure stays unknown (gap), never not-affected" });
            gaps.Add(new PlanGap { Subject = $"{dep.pkg} -> {Target} dependency edge", Detail = $"{dep.producer}'s own reference to {Target} is evidenced, but {dep.pkg}'s manifest dependency on {Target} is a future rung (nuspec-in-index); only {repo}'s lockfile (absent here) could evidence the consumer-side path" });
        }
        // a repository whose evidence was taken at more than one revision is not planned from — which revision's
        // rows describe it now, nothing says. Said here, so its absence from every wave is explained.
        foreach (var (repo, revisions) in _spanning.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            gaps.Add(new PlanGap { Subject = $"{repo} revision", Detail = $"{repo}'s evidence was taken at {revisions.Count} revisions ({string.Join(", ", revisions.Select(Short))}) — ua plans one revision of a repository. {repo} is NOT classified from these rows, NOT scheduled and NOT edited. Ingest one snapshot of {repo} (one scan directory), or rescan it" });
        foreach (var repo in affected.Where(r => !_team.ContainsKey(r)).OrderBy(r => r, StringComparer.Ordinal))
            gaps.Add(new PlanGap { Subject = $"{repo} ownership", Detail = $"{repo} absent from ownership.v0 — ownership unknown (never 'ours'); {repo} is NOT scheduled into a wave until ownership is established" });
        if (producers.Count == 0 && !externalTarget)
            gaps.Add(new PlanGap { Subject = $"{Target} producer", Detail = $"no pinned input declares who produces {Target}; zero producers invented (no heuristic, no name inference)" });
        if (externalTarget)
            gaps.Add(new PlanGap { Subject = $"{Target} producer", Detail = $"{Target} is declared external via producer-evidence.v0 externalPackages — attribution is evidence-backed; no scanner/advisory input is claimed (V0 does not ingest scanners)" });
        // F1b release-coupling gap
        foreach (var repo in _produced.Keys.Where(VersioningDiffers).OrderBy(r => r, StringComparer.Ordinal))
            gaps.Add(new PlanGap { Subject = $"{repo} release coupling", Detail = VersioningGapDetail(repo) });
        // declaration eligibility: a row that cannot establish membership never adds rule b or d — so a
        // repo dropping out of a plan is explained here, never silent. One entry per repo whose
        // unqualified rows name the target or a package an affected repo produces; rows naming other
        // packages are covered by that repo's own coverage diagnostic.
        var inScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Target };
        foreach (var repo in affected) foreach (var pkg in ProducedOf(repo)) inScope.Add(pkg);
        foreach (var (repo, rows) in _unqualified.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var declarations = rows.Where(f => f.Format != "cpm").ToList();
            var naming = declarations.Where(f => inScope.Contains(f.PackageId)).ToList();
            if (naming.Count == 0) continue;
            var sites = naming.Select(f => $"{f.PackageId} ({f.Path}:{f.Line})").Distinct(StringComparer.Ordinal).ToList();
            gaps.Add(new PlanGap
            {
                Subject = $"{repo} declaration not qualified",
                Detail = $"{declarations.Count} package reference row(s) cannot establish consumption: {string.Join(", ", sites)} — the scan's project-file extractor did not distinguish PackageReference Include from Update, so {repo} is NOT classified from these rows and no edit is derived from them. Rescan with a qualifying extractor, or rely on a resolved direct dependency",
            });
        }
        return gaps;
    }

    // ---------------- SPEC-007 findings (evidenced version disagreements) ----------------

    // T10/T10a (SPEC-007 §6). Disagreement = >1 distinct non-null, non-empty version among the
    // lockfile repo's rows for a package; null versions are unevidenced and never count/render.
    List<PlanFinding> BuildFindings()
    {
        var result = new List<PlanFinding>();
        var trailerShown = new HashSet<string>(StringComparer.Ordinal); // SPEC-012 §2.2: T10a once per repo (subject-first finding)
        foreach (var lf in _lockRepos) // SPEC-008 §5.2: findings are per-repo internal — cross-repo differences are never findings
        {
            var repo = lf.Repo;
            bool unsupportedGroups = _coverage.GetValueOrDefault(repo)?.Status == "gaps" &&
                _coverage[repo].Gaps.Any(g => g.Contains("packages-lock-group-unsupported") || g.Contains("target-framework group is unsupported"));
            static string Ord(string? s) => s ?? "";
            foreach (var grp in lf.Rows.GroupBy(r => r.PackageId, StringComparer.OrdinalIgnoreCase)) // SPEC-021 §2(e): one resolution disagreement however spelled
            {
                var versions = grp.Where(r => !string.IsNullOrEmpty(r.Version)).Select(r => r.Version!).Distinct().ToList();
                if (versions.Count < 2) continue;
                // SPEC-012 §2.1: from-version markers appear ONLY on the delta package's finding — an
                // unrelated package coincidentally on oldVersion is not about the delta.
                var spelling = grp.OrderBy(r => r.PackageId, StringComparer.Ordinal).First().PackageId; // SPEC-021 §2(e): reported spelling = ordinal-first of the group (deterministic)
                var markFromVersion = PkgEq(grp.Key, Target); // SPEC-012 marker — the norm since SPEC-021, not the exception
                var resolutions = grp.Where(r => !string.IsNullOrEmpty(r.Version))
                    .OrderBy(r => Ord(r.Lockfile), StringComparer.Ordinal).ThenBy(r => Ord(r.Tfm), StringComparer.Ordinal)
                    .Select(r => markFromVersion && Apply.CompareCore(r.Version!, _c.OldVersion) == 0
                        ? $"{r.Version} in {Ord(r.Lockfile)} ({Ord(r.Tfm)}) [delta from-version]"
                        : $"{r.Version} in {Ord(r.Lockfile)} ({Ord(r.Tfm)})")
                    .ToList();
                var detail = $"{repo} resolves {spelling} to {versions.Count} versions across its lockfile/TFM resolution groups: {string.Join("; ", resolutions)} — evidenced disagreement, not an error; V0 schedules {repo} once at unit level and picks no winner (convergence is deliberately out of scope, §10)";
                if (unsupportedGroups && trailerShown.Add(repo)) // once per repo, and this loop is subject-sorted per repo
                    detail += $"; {repo} also has lockfile groups the scanner could not parse and contributed no rows — those resolutions stay unevidenced (coverage gap)";
                result.Add(new PlanFinding { Subject = $"{repo} version disagreement: {spelling}", Detail = detail });
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Subject + "\0" + a.Detail, b.Subject + "\0" + b.Detail));
        return result;
    }

    // ---- templates (SPEC-003 §4.1) ----
    static string T1(string producer, string pkg, string version) => $"{producer} publishes {pkg} >= {version} (stated, not verified live)";
    static string T4(string producer, string pkg, string dep, string depVersion) => $"{producer} publishes {pkg} rebuilt against {dep} {depVersion} (stated, not verified live)";
    static string T5(string pkg, string version) => $"{pkg} {version} available from the public feed ({pkg} declared external via producer-evidence.v0; stated, not verified live)";
    static string T6(string team, string pkg, string version) => $"external {team} releases {pkg} >= {version} (request/await — outside our change authority; escalation path is the coordination step, not a PR)";
    static string T6a(string pkg, string version) => $"{pkg} >= {version} available and restorable from the consumer environment (stated, not verified live)";
    static string T7(string pkg, string repo) => $"awaiting publication of {pkg}: producer-evidence.v0 declares {pkg} publicationStatus = unpublished — {repo}'s wave can never be 'ready' while the sidecar says unpublished";
    static string T7a(string producer, string pkg) => $"{producer} publishes {pkg} (cite: producer-evidence.v0 {pkg} publicationStatus = unpublished; stated, not verified live)";
    static string T8(string pkg, string repo, string version) => $"producer of {pkg} is unknown — no producer wave is derivable; {repo}'s wave proceeds only after the producer is identified and {pkg} {version} is available";
    static string T8a(string pkg, string version) => $"{pkg} {version} exists on the configured feed and authenticated restore succeeds (stated, not verified live)";
    static string T9(string cid, string pkg, string version) => $"{cid} resolved: authoritative producer of {pkg} determined by human decision; then {pkg} {version} published (stated, not verified live)";
}
