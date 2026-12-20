using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpgradeAuthority;

// ---- the upgrade-plan layer, slice 2 (docs/UPGRADE-PLAN-DESIGN.md): the estate join,
// the per-repo update driver (surface 1), and the per-TFM estate view (surface 2).
// The engine's laws are mirrored, not weakened: package identity joins OrdinalIgnoreCase
// (SPEC-021 §2(c)), already-satisfied sites never downgrade, prerelease/floating sites stay
// unresolved (N3). Every edit is decided by the one rule apply and push use (Apply.DecideSites,
// docs/contracts/ua-dependency-graph-v0.md §26): a site is an edit only when a checkout bound to
// the evidence establishes it. Execution binds the checkout again and re-checks every file before
// the first write — 0 occurrences = stale evidence, >1 = ambiguous — the Apply law, same
// refusals, never a guess.

public static class Upgrade
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true, Encoder = StableJsonEncoder.Instance };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = StableJsonEncoder.Instance };

    // full 4-part rank (CompareCore orders by the first differing part only — it cannot
    // order 15.0.2 vs 15.0.4 as a comparison key)
    internal static int Rank(string a, string b)
    {
        var pa = Apply.ParseCorePublic(a); var pb = Apply.ParseCorePublic(b);
        if (pa is null || pb is null) return string.CompareOrdinal(a, b);
        for (var i = 0; i < 4; i++)
        {
            var x = i < pa.Length ? pa[i] : 0; var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private static bool TryLoadEvidence(string fixtureDir, out PackageEvidence? evidence, out string error, out HashSet<string> unqualifiedOnly)
    {
        evidence = null; error = ""; unqualifiedOnly = new(StringComparer.Ordinal);
        var evidencePath = Path.Combine(Path.GetFullPath(fixtureDir), "input", "package-evidence.v0.json");
        if (!File.Exists(evidencePath)) { error = $"fixture has no input/package-evidence.v0.json: {fixtureDir}"; return false; }
        try { evidence = JsonSerializer.Deserialize<PackageEvidence>(File.ReadAllText(evidencePath), ReadOpts); }
        catch (JsonException ex) { error = $"package-evidence is not valid JSON: {ex.Message}"; return false; }
        if (evidence is null) { error = "package-evidence is empty"; return false; }
        // Only rows that establish membership are live pins (Eligibility in Models.cs): an unqualified
        // declaration is edit-site metadata and never a pin to move. Repos whose every row is such
        // metadata are named, so a targeted update can say why it has nothing to do.
        var every = evidence.Facts;
        evidence.Facts = Eligibility.ConsumerFacts(evidence);
        var live = evidence.Facts.Select(f => f.Repo).ToHashSet(StringComparer.Ordinal);
        unqualifiedOnly = every.Select(f => f.Repo).Where(r => !live.Contains(r)).ToHashSet(StringComparer.Ordinal);
        return true;
    }

    // the one wording for "this repository has no live pin" — the targeted refusal, the sweep's skip
    // line, and the notes of the two readers that would otherwise simply not mention the repository
    internal const string UnqualifiedOnlyNote = "every package row for it is an unqualified declaration (the scan could not distinguish PackageReference Include from Update); nothing to count until a qualifying rescan, or a resolved direct dependency corroborates a row — see the repo's coverage";

    private static bool TryLoadEvidence(string fixtureDir, out PackageEvidence? evidence, out string error)
        => TryLoadEvidence(fixtureDir, out evidence, out error, out _);

    internal static Dictionary<string, Pegs.Resolved> LoadPegs(string? master, string? estate)
    {
        if (master is null && estate is null) return new Dictionary<string, Pegs.Resolved>(StringComparer.OrdinalIgnoreCase);
        var m = BootstrapPegs(master);
        var e = BootstrapPegs(estate);
        return Pegs.Merge(m, e).ByPackage;
    }

    // the delta-bootstrap precedent: a passed-but-missing pegs file is CREATED as an empty
    // valid document (with a note naming the shapes) — the operator fills it, never fights a
    // raw FileNotFoundException mid-run
    private static PegsFile BootstrapPegs(string? path)
    {
        if (path is null) return new PegsFile();
        if (File.Exists(path)) return Pegs.Load(path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        Program.WriteArtifactFile(path, JsonSerializer.Serialize(new PegsFile(), WriteOpts).ReplaceLineEndings("\n") + "\n");
        Console.Error.WriteLine($"note: {path} did not exist — created an empty pegs file. The shapes: exact (pegged at a version), maxExclusive (a hard ceiling like Moq < 4.20), forceMax (a floor), and the allowPrerelease flag — see README 'The upgrade-plan layer' for copy-paste entries");
        return new PegsFile();
    }

    // ------------------------------------------------------------------ estate join ----
    // Fill usedVersions/usedByRepos/InUse from the fixture's live pins. The join is a fresh
    // projection of the CURRENT fixture: touched packages get their joins recomputed; probed
    // records are never rewritten; a pinned-but-unprobed version gains a stub record
    // (undetermined TFMs — onboarding territory) carrying InUse so the next probe preserves it.
    public static int Join(string cacheDir, string fixtureDir)
    {
        if (!TryLoadEvidence(fixtureDir, out var evidence, out var error, out var unqualifiedOnly)) { Console.Error.WriteLine($"error: {error}"); return 1; }
        if (unqualifiedOnly.Count > 0)
            Console.Error.WriteLine($"note: {unqualifiedOnly.Count} repository(ies) are not counted as usage by this join ({string.Join(", ", unqualifiedOnly.Order(StringComparer.Ordinal))}) — {UnqualifiedOnlyNote}");
        Directory.CreateDirectory(cacheDir);
        var touched = new SortedDictionary<string, (Dictionary<string, SortedSet<string>> ByVersion, SortedSet<string> Repos)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fact in evidence!.Facts)
        {
            if (fact.PackageId.Length == 0 || fact.Repo.Length == 0) continue;
            if (!touched.TryGetValue(fact.PackageId, out var entry))
                entry = touched[fact.PackageId] = (new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase), new SortedSet<string>(StringComparer.Ordinal));
            // ANY non-empty constraint is usage evidence — including prerelease pins
            // (StyleCop.Analyzers pinned at 1.2.0-beta.556 for years: dropping it emptied
            // usedVersions and hid the estate's own usage from the layer)
            if (fact.DeclaredConstraint.Length > 0)
            {
                if (!entry.ByVersion.TryGetValue(fact.DeclaredConstraint, out var repos)) entry.ByVersion[fact.DeclaredConstraint] = repos = new SortedSet<string>(StringComparer.Ordinal);
                repos.Add(fact.Repo);
            }
            entry.Repos.Add(fact.Repo);
        }
        var joined = 0;
        foreach (var (packageId, entry) in touched)
        {
            var cache = CompatCache.Load(cacheDir, packageId) ?? new CompatCacheFile { Id = packageId };
            cache.UsedVersions = entry.ByVersion.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);
            cache.UsedByRepos = entry.Repos.ToList();
            var pinnedVersions = entry.ByVersion.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var record in cache.Versions) record.InUse = pinnedVersions.Contains(record.Version);
            foreach (var version in pinnedVersions.Where(v => !cache.Versions.Any(r => r.Version.Equals(v, StringComparison.OrdinalIgnoreCase))))
                cache.Versions.Add(new CompatVersion
                {
                    Version = version, InUse = true,
                    Note = Apply.ParseCorePublic(version) is null
                        ? "prerelease pin — in use, never a ceiling candidate (the probe records its assets when the feed carries it)"
                        : "in use but unprobed — TFMs undetermined (onboarding)",
                });
            Program.WriteArtifactFile(CompatCache.CachePath(cacheDir, packageId), JsonSerializer.Serialize(cache, WriteOpts).ReplaceLineEndings("\n") + "\n");
            joined++;
        }
        // THE PRUNE (2026-11-13, the system.commandline.hosting mystery): the cache mirrors the
        // CURRENT scoped estate — packages whose only consumer left the scope (or the estate)
        // must leave the cache too, or stale pre-scope entries haunt every later census as
        // compat-blocked rows the operator cannot explain. The cache is regenerable (feed truth
        // re-fetches in seconds); pruning deletes nothing precious.
        var pruned = 0;
        foreach (var cacheFile in Directory.GetFiles(cacheDir, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(cacheFile);
            if (touched.Keys.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
            File.Delete(cacheFile);
            pruned++;
            Console.Error.WriteLine($"pruned {id}: no longer consumed by the scoped estate");
        }
        Console.Error.WriteLine($"joined {joined} package(s) from the fixture into the cache ({cacheDir})" + (pruned > 0 ? $" — pruned {pruned} stale entr{(pruned == 1 ? "y" : "ies")}" : ""));
        return 0;
    }

    // Repo TFM evidence, three channels (any one suffices): the lockfile envelope carries a tfm
    // per row; the repo-frameworks channel carries the csproj's own TargetFrameworkDeclared
    // facts (the estate-wide source — no lockfiles or build output needed); a fact's own tfm
    // field is the rare third. A csproj PackageReference names no framework, so real estates
    // rely on the first two.
    internal static Dictionary<string, List<string>> LoadRepoTfms(string fixtureDir)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lockPath = Path.Combine(Path.GetFullPath(fixtureDir), "input", "lockfile-rows.v2.json");
        if (File.Exists(lockPath))
        {
            try
            {
                var v2 = JsonSerializer.Deserialize<LockfileRowsV2>(File.ReadAllText(lockPath), ReadOpts);
                if (v2 is not null)
                    foreach (var repo in v2.Repos)
                    {
                        var tfms = repo.Rows.Where(r => !string.IsNullOrWhiteSpace(r.Tfm)).Select(r => r.Tfm!.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.Ordinal).ToList();
                        if (tfms.Count > 0) map[repo.Repo] = tfms;
                    }
            }
            catch (JsonException) { /* unparseable lockfile channel: no TFM evidence — never guessed */ }
        }
        var fwPath = Path.Combine(Path.GetFullPath(fixtureDir), "input", "repo-frameworks.v0.json");
        if (File.Exists(fwPath))
        {
            try
            {
                var fw = JsonSerializer.Deserialize<RepoFrameworksFile>(File.ReadAllText(fwPath), ReadOpts);
                if (fw is not null)
                    foreach (var repo in fw.Repos)
                    {
                        var tfms = repo.Tfms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.Ordinal).ToList();
                        if (tfms.Count == 0) continue;
                        if (map.TryGetValue(repo.Repo, out var existing)) existing.AddRange(tfms.Where(t => !existing.Contains(t, StringComparer.OrdinalIgnoreCase)));
                        else map[repo.Repo] = tfms;
                    }
            }
            catch (JsonException) { /* unparseable frameworks channel: the lockfile channel stands */ }
        }
        return map;
    }

    // ------------------------------------------------------------ shared resolution ----
    internal sealed record PackageResolution(
        string PackageName, string? PotentialMax, string? AllowedMax, Pegs.Resolved? Peg,
        string Status, bool Pegged, bool LicenseShift, string? Note, IReadOnlyList<string> Tfms);

    // Resolve one consumed package for a repo whose evidenced TFM set is tfms: potentialMax
    // from the cheap feed list; allowedMax = min over TFMs of the compat ceiling under the
    // peg bound (min-with-unknown = unknown — one TFM with no compatible probed version
    // blocks the whole package); a forceMax floor above the ceiling is a typed violation.
    internal static PackageResolution Resolve(CompatCacheFile? cache, IReadOnlyList<string> tfms, Pegs.Resolved? peg, IReadOnlyList<string> allPins)
    {
        // the pin math is EXACT-VERSION-only: stable pins AND specific prerelease pins are both
        // semver-comparable (1.3.180 provably outranks 1.2.0-beta.556 — the VS-update law).
        // Floating/range/redacted constraints stay unresolved (the N3 law, precise scope now).
        var pins = allPins.Where(Apply.IsExactVersion).ToList();
        var floatingPins = allPins.Where(v => !Apply.IsExactVersion(v)).ToList();
        string? potentialMax = null;
        if (cache is not null)
        {
            var eligible = peg?.AllowPrerelease == true
                ? cache.AllVersionsSimple.Where(v => v.Contains('-') || Apply.ParseCorePublic(v) is not null) // the operator opted into prerelease eligibility
                : cache.AllVersionsSimple.Where(v => Apply.ParseCorePublic(v) is not null);                    // stable-only: the default
            potentialMax = eligible.OrderByDescending(v => v, Comparer<string>.Create((a, b) => Apply.CompareSemver(a, b))).FirstOrDefault();
        }
        if (cache is null)
            return new PackageResolution("", potentialMax, null, peg, "unknown-package", peg is not null, false, "no compatibility cache entry — run discover-max (onboarding)", tfms);
        if (tfms.Count == 0)
            return new PackageResolution(cache.Id, potentialMax, null, peg, "tfm-unknown", peg is not null, LicenseShift(cache), "the repo's target framework is not evidenced (no tfm on any fact) — cannot compute a ceiling", tfms);
        string? ceiling = null; string? blocked = null;
        var allowPre = peg?.AllowPrerelease == true;
        foreach (var tfm in tfms)
        {
            var one = CompatCache.Ceiling(cache, tfm, peg?.BoundKind, peg?.BoundVersion, maxVersion: potentialMax, allowPrerelease: allowPre); // feed-truth caps the recommendation
            if (one is null) { blocked = tfm; break; }
            if (ceiling is null || Rank(one, ceiling) < 0) ceiling = one;
        }
        if (blocked is not null)
        {
            var feedStable = cache.AllVersionsSimple.Count(v => Apply.ParseCorePublic(v) is not null);
            var note = feedStable == 0
                ? "every published version of this package is prerelease — no stable ceiling exists (the estate's pin, if any, is never guessed)"
                : $"no probed version of this package admits {blocked} (onboarding or an empty peg-bounded set)";
            // A blocked row says WHICH "no" it is. The consumer's framework is classified first:
            // one the compatibility table cannot read is UNKNOWN. Then the evidence is checked
            // for legibility: a probed record carrying an asset spelling this build cannot read
            // is UNKNOWN too, and the note names the re-probe. Only then: records exist and none
            // of them admits the consumer = UNSUPPORTED (a fact about this package on this
            // framework). Otherwise the sentence above stands — no probed record carries TFM
            // evidence yet (onboarding), or the peg bound emptied a set that would otherwise have
            // admitted. Every one of them leaves allowedMax null: no edit, ever.
            var evidenced = cache.Versions.Where(v => v.TargetFrameworks.Count > 0).ToList();
            var unreadable = evidenced.SelectMany(v => v.TargetFrameworks).Where(t => !CompatCache.IsReadableAsset(t))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Take(8).ToList();
            if (feedStable > 0 && !CompatCache.IsConsumerTfm(blocked))
                note = $"{blocked} is not a consumer framework the compatibility table classifies (.NET Framework net4xx, .NET 5+ netX.Y, and their long NuGet spellings) — support is unknown and no ceiling is guessed";
            else if (unreadable.Count > 0)
                note = $"support for {blocked} is unknown: {evidenced.Count} probed version(s) carry an asset spelling this build cannot read ({string.Join(", ", unreadable)}) — delete the cache entry and run discover-max again";
            else if (evidenced.Count > 0 && evidenced.All(v => CompatCache.SupportsTfm(v.TargetFrameworks, blocked) != true))
                note = $"unsupported on {blocked}: {evidenced.Count} probed version(s) and none carries an asset this framework can run (assets: {string.Join(", ", evidenced.SelectMany(v => v.TargetFrameworks).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Take(8))})";
            return new PackageResolution(cache.Id, potentialMax, null, peg, "compat-blocked", peg is not null, LicenseShift(cache), note, tfms);
        }
        var floor = peg?.FloorVersion;
        if (floor is not null && (ceiling is null || Apply.CompareSemver(ceiling, floor) < 0))
            return new PackageResolution(cache.Id, potentialMax, ceiling, peg, "floor-violation", true, LicenseShift(cache), $"forceMax floor {floor} is unreachable on this TFM set (ceiling {ceiling})", tfms);
        var mathPins = allowPre ? allPins.Where(Apply.IsExactVersion).Concat(pins).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : pins; // the opt-in admits prerelease TARGETS; pins are already exact
        if (mathPins.Count > 0)
        {
            var highest = mathPins.OrderByDescending(v => v, Comparer<string>.Create((a, b) => Apply.CompareSemver(a, b))).First();
            if (Apply.CompareSemver(highest, ceiling!) > 0)
                return new PackageResolution(cache.Id, potentialMax, ceiling, peg, "pin-above-ceiling", peg is not null, LicenseShift(cache), $"a pin ({highest}) sits above the computed ceiling ({ceiling}) — the cache is stale or predates the pin; NEVER downgraded, refresh the cache", tfms);
            if (Apply.CompareSemver(highest, ceiling!) == 0)
                return new PackageResolution(cache.Id, potentialMax, ceiling, peg, "current", peg is not null, LicenseShift(cache), null, tfms);
        }
        if (floatingPins.Count > 0 && pins.Count == 0 && !allowPre)
            return new PackageResolution(cache.Id, potentialMax, ceiling, peg, "prerelease-pin", peg is not null, LicenseShift(cache),
                $"pinned at {string.Join(", ", floatingPins.Order(StringComparer.Ordinal))} — floating/range constraints are never guessed (N3); the stable ceiling is shown for reference", tfms);
        return new PackageResolution(cache.Id, potentialMax, ceiling, peg, "would-update", peg is not null, LicenseShift(cache), null, tfms);
    }

    private static bool LicenseShift(CompatCacheFile cache)
    {
        var licenses = cache.Versions.Where(v => v.License is { Length: > 0 }).Select(v => v.License!).Distinct(StringComparer.Ordinal).ToList();
        return licenses.Count > 1;
    }

    private static Dictionary<string, object?> PegRow(Pegs.Resolved? peg) => peg is null
        ? null!
        : new Dictionary<string, object?> { ["kind"] = peg.BoundKind ?? "forceMax", ["version"] = peg.BoundVersion ?? peg.FloorVersion };

    // ------------------------------------------------------- surface 1: ua update ----
    public sealed record UpdateOptions(string FixtureDir, string Repo, string ReposRoot, string CacheDir, string? MasterPegs, string? EstatePegs, bool Apply, string? OutPath, bool UpdateDotNet);

    // The checkout of one repository, bound before anything in it is read (docs/contracts/ua-dependency-graph-v0.md §24).
    // Null, with the reason, when the directory is not there or cannot be shown to be the repository at the
    // revision the evidence was taken at.
    private static (BoundCheckout? Checkout, string? Why) BindCheckout(Engine engine, string repo, string repoDir)
    {
        if (!Directory.Exists(repoDir)) return (null, $"no checkout under --repos-root (expected {repoDir})");
        return CheckoutBinding.Bind(repoDir, engine.RepoOfOrigin, name => engine.RepoNamed(name), r => engine.EvidenceRevision(r));
    }

    // One run of the per-repository sweep. `Why`: why a run that returned non-zero did.
    private sealed record UpdateRun(int Rc, string? Text, bool? CheckoutVerified, string? Why);

    public static (int Rc, string? Text) Update(UpdateOptions o)
    {
        var run = UpdateCore(o, EngineFor(o.FixtureDir));
        if (run.Rc == 0 && run.CheckoutVerified is false)
            Console.Error.WriteLine($"note: {RepoLeaf(o.Repo)}: checkout not verified — {run.Why}; the plan is advisory (no edit is derived)");
        return (run.Rc, run.Text);
    }

    // The engine every consumer of edit derivation reads (contract §26): the same rows, classified the same
    // way, as ua apply and ua push. Null, with the reason printed, when the fixture does not load.
    private static Engine? EngineFor(string fixtureDir)
    {
        if (!File.Exists(Path.Combine(Path.GetFullPath(fixtureDir), "input", "package-evidence.v0.json")))
        { Console.Error.WriteLine($"error: fixture has no input/package-evidence.v0.json: {fixtureDir}"); return null; }
        try { return Program.LoadEngine(fixtureDir, sidecarsRequired: false); }
        catch (UaException ex) { Console.Error.WriteLine($"error: {ex.Message}"); return null; }
    }

    private static UpdateRun UpdateCore(UpdateOptions o, Engine? engine)
    {
        if (o.UpdateDotNet)
        { Console.Error.WriteLine("error: --update-dot-net is RESERVED in V0 — TFM-touching moves need compatibility proof plus an explicit hand (the brief: -keep-dot-net is the only V0 behavior)"); return new(1, null, null, "--update-dot-net is reserved"); }
        if (engine is null) return new(1, null, null, "the fixture does not load");
        var pegs = LoadPegs(o.MasterPegs, o.EstatePegs);
        // repo matching: the fixture's keys are FULL keys (host/org/repo-shaped) — the operator
        // knows the folder name. Accept the leaf form (unambiguous when only one key carries it;
        // ambiguous = typed refusal listing the candidates, never a guess)
        var every = engine.SourceRowsView.Keys.ToList();
        var live = engine.FactsView.Keys.ToHashSet(StringComparer.Ordinal);
        var noLivePin = engine.UnqualifiedView.Keys.Where(r => !live.Contains(r)).ToList();
        var repoKey = o.Repo;
        if (!every.Contains(repoKey))
        {
            var byLeaf = every.Where(r => RepoLeaf(r).Equals(o.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byLeaf.Count > 1)
            { Console.Error.WriteLine($"error: '{o.Repo}' matches multiple fixture keys — pick one explicitly: {string.Join(", ", byLeaf.Order(StringComparer.Ordinal))}"); return new(1, null, null, "ambiguous repo key"); }
            if (byLeaf.Count == 1) repoKey = byLeaf[0];
        }
        if (!live.Contains(repoKey))
        {
            if (noLivePin.Contains(repoKey) || noLivePin.Any(r => RepoLeaf(r).Equals(o.Repo, StringComparison.OrdinalIgnoreCase)))
            {
                Console.Error.WriteLine($"error: repo '{o.Repo}' has no live pin in the fixture — {UnqualifiedOnlyNote}");
                return new(1, null, null, "no live pin");
            }
            if (engine.SpanningRevisions.TryGetValue(repoKey, out var revisions))
            {
                Console.Error.WriteLine($"error: repo '{o.Repo}' has evidence taken at {revisions.Count} revisions ({string.Join(", ", revisions.Select(r => r[..Math.Min(12, r.Length)]))}) — ua updates one revision of a repository; ingest one snapshot of it, or rescan it");
                return new(1, null, null, "evidence taken at several revisions");
            }
            var hints = live.Where(r => r.Contains(o.Repo, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Take(5).ToList();
            if (hints.Count == 0) hints = live.Order(StringComparer.Ordinal).Take(5).ToList();
            Console.Error.WriteLine($"error: repo '{o.Repo}' has no facts in the fixture. Closest fixture keys: {string.Join(", ", hints)}");
            return new(1, null, null, "no facts in the fixture");
        }
        var repoLeaf = RepoLeaf(repoKey);
        var repoDir = Path.Combine(Path.GetFullPath(o.ReposRoot), repoLeaf);
        // The checkout is bound BEFORE anything in it is read. A plan (the preview) is written with or without
        // one: without it derives no edit and says so. Execution writes only into a checkout shown to be the
        // repository at the evidence revision — and never into a snapshot, which is immutable by statement.
        var (checkout, unbound) = BindCheckout(engine, repoKey, repoDir);
        if (o.Apply)
        {
            if (checkout is null)
            { Console.Error.WriteLine($"error: checkout not verified — {unbound}; no edit is derived"); return new(Apply.RefusalExit, null, false, unbound); }
            if (checkout.Immutable)
            {
                var why = "the checkout is a verified snapshot — immutable, and ua does not write into it";
                Console.Error.WriteLine($"error: {why}; ua update --apply writes in a git checkout at the evidence revision ({checkout.Revision[..Math.Min(12, checkout.Revision.Length)]})");
                return new(Apply.RefusalExit, null, true, why);
            }
        }

        var repoFacts = engine.FactsView[repoKey];
        var repoTfms = LoadRepoTfms(o.FixtureDir); // the lockfile channel: where a repo's TFMs are actually evidenced
        var tfms = repoFacts.Where(f => f.Tfm is { Length: > 0 }).Select(f => f.Tfm!)
            .Concat(repoTfms.TryGetValue(repoKey, out var lt) ? lt : Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.Ordinal).ToList();

        var packageRows = new List<Dictionary<string, object?>>();
        var pending = new List<(Apply.ApplyEdit Edit, Dictionary<string, object?> Row)>(); // execution: the edits to write
        foreach (var group in repoFacts.GroupBy(f => f.PackageId, PkgComparer.Instance).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var cache = CompatCache.Load(o.CacheDir, group.Key);
            var peg = pegs.TryGetValue(group.Key, out var p) ? p : null;
            var pins = group.Where(f => Apply.IsExactVersion(f.DeclaredConstraint))
                .Select(f => f.DeclaredConstraint).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var resolution = Resolve(cache, tfms, peg, pins);
            var row = new Dictionary<string, object?>
            {
                ["packageName"] = group.Key,
                ["potentialMax"] = resolution.PotentialMax,
                ["allowedMax"] = resolution.AllowedMax,
                ["pegged"] = resolution.Pegged,
                ["peg"] = PegRow(resolution.Peg),
                ["status"] = resolution.Status,
                ["licenseShift"] = resolution.LicenseShift,
            };
            var edits = new List<Dictionary<string, object?>>();
            var notes = new List<string>();
            if (resolution.AllowedMax is { } target && resolution.Status is not ("pin-above-ceiling" or "floor-violation"))
            {
                // The one rule apply and push derive edits under (Apply.DecideSites): a site is an edit only when
                // a checkout verified for this repository at the evidence revision establishes it and the site
                // verifier finds the version there once. The preview lists exactly what execution writes.
                var sites = Apply.DecideSites(engine, repoKey, group.Key, target, checkout, unbound, null, BelowTarget);
                foreach (var e in sites.Edits)
                {
                    var edit = new Dictionary<string, object?>
                    {
                        ["path"] = e.Path, ["line"] = e.Line, ["attribute"] = AttrName(e),
                        ["fromVersion"] = e.OldVersion, ["toVersion"] = e.NewVersion,
                        ["constraintSource"] = e.ConstraintSource,
                    };
                    edits.Add(edit);
                    pending.Add((e, edit));
                }
                // a candidate that is not an edit stays visible, with its reason: advisory (no verified
                // checkout), kept (the project's resolution goes through another site) or refused
                if (sites.Advisory is { } advisory) notes.Add(advisory);
                var kept = sites.Kept.Except(sites.Refused, StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToList(); // a refused site is reported once, as refused
                if (kept.Count > 0) notes.Add("not edited: " + string.Join("; ", kept));
                if (sites.Refused.Count > 0) notes.Add("refused, not edited: " + string.Join("; ", sites.Refused.Distinct(StringComparer.Ordinal)));
            }
            row["edits"] = edits;
            var note = string.Join(" | ", new[] { resolution.Note }.Concat(notes).Where(n => !string.IsNullOrEmpty(n)));
            row["note"] = note.Length > 0 ? note : null;
            packageRows.Add(row);
        }
        if (o.Apply && pending.Count > 0)
        {
            // Revalidated before anything is written: the checkout is bound again, and every file an edit sits
            // in is read again through that binding and the site verifier — the bytes decided on are the bytes
            // rewritten. Any difference refuses the whole write; nothing is written on a guess.
            var (again, whyAgain) = BindCheckout(engine, repoKey, repoDir);
            if (again is null)
            { Console.Error.WriteLine($"error: the checkout changed since it was verified — {whyAgain}; nothing was written"); return new(Apply.RefusalExit, null, false, whyAgain); }
            var verifiedTexts = new Dictionary<string, (string Resolved, string Text)>(Fs.Identity);
            var files = new List<(string Resolved, List<(Apply.ApplyEdit Edit, Dictionary<string, object?> Row, int Line, string Old, string New, int Col)> Changes)>();
            foreach (var (e, editRow) in pending)
            {
                var (ok, err, change) = Apply.VerifySite(again, e, verifiedTexts);
                if (!ok)
                { Console.Error.WriteLine($"error: the checkout changed since it was verified — {e.Path}:{e.Line} {e.OldVersion}: {err}; nothing was written"); return new(Apply.RefusalExit, null, false, "changed since verified"); }
                var file = files.FirstOrDefault(x => Fs.Identity.Equals(x.Resolved, change!.Value.Resolved));
                if (file.Resolved is null) files.Add((change!.Value.Resolved, [(e, editRow, change.Value.Line, change.Value.Old, change.Value.New, change.Value.Col)]));
                else if (!file.Changes.Any(c => Fs.Identity.Equals(c.Edit.Path, e.Path) && c.Line == change!.Value.Line && c.Col == change.Value.Col))
                    file.Changes.Add((e, editRow, change!.Value.Line, change.Value.Old, change.Value.New, change.Value.Col));
            }
            foreach (var (resolved, changes) in files.OrderBy(f => f.Resolved, StringComparer.Ordinal))
            {
                var text = verifiedTexts[resolved].Text; // the bytes the verifier read — the filesystem is not consulted again
                var crlf = text.Contains("\r\n");
                var hadFinalNewline = text.EndsWith("\n");
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
                if (lines.Count > 0 && lines[^1] == "" && hadFinalNewline) lines.RemoveAt(lines.Count - 1);
                // replace EXACTLY the verified occurrence (line + column), bottom-up and right-to-left within a
                // line — a same-line neighbor carrying the identical version attribute is never rewritten
                foreach (var g in changes.GroupBy(c => c.Line).OrderByDescending(g => g.Key))
                    foreach (var c in g.OrderByDescending(c => c.Col))
                        lines[c.Line - 1] = lines[c.Line - 1].Remove(c.Col, c.Old.Length).Insert(c.Col, c.New);
                var after = string.Join(crlf ? "\r\n" : "\n", lines) + (hadFinalNewline ? (crlf ? "\r\n" : "\n") : "");
                try
                {
                    again.Write(resolved, after);
                    foreach (var c in changes) c.Row["applied"] = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { foreach (var c in changes) { c.Row["applied"] = false; c.Row["refusal"] = $"write failed: {ex.Message}"; } }
            }
        }
        var report = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "repo-update.v0",
            ["repo"] = repoKey,
            ["mode"] = o.Apply ? "applied" : "plan",
            ["tfms"] = tfms,
            ["packages"] = packageRows,
        };
        var textOut = JsonSerializer.Serialize(report, WriteOpts).ReplaceLineEndings("\n") + "\n";
        if (o.OutPath is { } op) Program.WriteArtifactFile(op, textOut); // the batch driver passes a per-repo path; Update honors it directly
        return new(0, textOut, checkout is not null, unbound);
    }

    // ua update's own law for "below the target": an exact version (stable or a specific prerelease) compares by
    // semver — beta to stable is a provable upgrade; anything else is not comparable and stays unresolved
    private static int? BelowTarget(string constraint, string target) => Apply.IsExactVersion(constraint) ? Apply.CompareSemver(constraint, target) : null;

    // The FILE attribute an edit rewrites: E2's evidence spells "PackageVersion/Version"
    private static string AttrName(Apply.ApplyEdit e) => e.Attribute == "PackageVersion/Version" ? "Version" : e.Attribute;

    // --------------------------------------------- the batch driver: --all-max ----
    // PER LAYER, PR MERGE, NEW VERSION (Joe's law): the batch never automates the internal
    // cascade — the FEED is the barrier (a consumer can only move to a version that is
    // PUBLISHED), and the operator drives the cadence: sweep the layer, apply, publish the
    // next internal version, merge, sweep again. Each repo gets its own plan report so the
    // review and the apply stay per-repo decisions.
    public sealed record UpdateAllOptions(string FixtureDir, string ReposRoot, string CacheDir, string? MasterPegs, string? EstatePegs, bool Apply, string OutDir, int PlanLimit = 0);

    public static (int Rc, int Planned, int Applied, List<string> Skipped) UpdateAll(UpdateAllOptions o)
    {
        var engine = EngineFor(o.FixtureDir);
        if (engine is null) return (1, 0, 0, []);
        Directory.CreateDirectory(o.OutDir);
        var live = engine.FactsView.Keys.ToHashSet(StringComparer.Ordinal);
        var planned = 0; var applied = 0; var advisory = 0;
        var skipped = new List<string>();
        // a repository whose every row is an unqualified declaration has nothing to move: the sweep names it here, never silent
        skipped.AddRange(engine.UnqualifiedView.Keys.Where(r => !live.Contains(r)).Order(StringComparer.Ordinal).Select(repo => $"{RepoLeaf(repo)} (no live pin — {UnqualifiedOnlyNote})"));
        // a repository whose evidence was taken at more than one revision: nothing is planned from it until one snapshot is ingested
        skipped.AddRange(engine.SpanningRevisions.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{RepoLeaf(kv.Key)} (evidence taken at {kv.Value.Count} revisions — ingest one snapshot of it, or rescan it)"));
        foreach (var repo in live.Order(StringComparer.Ordinal))
        {
            var leaf = RepoLeaf(repo);
            var repoDir = Path.Combine(Path.GetFullPath(o.ReposRoot), leaf);
            if (o.Apply && !Directory.Exists(repoDir))
            {
                skipped.Add($"{leaf} (no checkout under {o.ReposRoot})");
                continue;
            }
            var run = UpdateCore(new UpdateOptions(o.FixtureDir, repo, o.ReposRoot, o.CacheDir, o.MasterPegs, o.EstatePegs, o.Apply, Path.Combine(o.OutDir, leaf + ".update-plan.json"), UpdateDotNet: false), engine);
            if (run.Rc != 0)
            {
                skipped.Add(run.Rc == Apply.RefusalExit ? $"{leaf} (checkout not verified — {run.Why}; nothing written)" : $"{leaf} (update exited {run.Rc})");
                continue;
            }
            planned++;
            if (o.Apply) applied++;
            else if (run.CheckoutVerified is false) advisory++;
            Console.Error.WriteLine($"all-max {leaf}: plan written" + (o.Apply ? " + applied" : ""));
        }
        // the sweep without checkouts is an overview: every plan it wrote derives no edit until a checkout is verified
        if (!o.Apply && advisory > 0)
            Console.Error.WriteLine($"note: {advisory} repo(s) had no verified checkout — their plans are advisory (no edit is derived; each plan's notes say why)");
        return (0, planned, applied, skipped);
    }

    // ------------------------------------------------- surface 2: ua upgrade-plan ----
    public sealed record ViewOptions(string FixtureDir, string CacheDir, string? MasterPegs, string? EstatePegs, string? OutPath);

    public static (int Rc, string? Text) View(ViewOptions o)
    {
        if (!TryLoadEvidence(o.FixtureDir, out var evidence, out var error, out var unqualifiedOnly)) { Console.Error.WriteLine($"error: {error}"); return (1, null); }
        if (unqualifiedOnly.Count > 0)
            Console.Error.WriteLine($"note: {unqualifiedOnly.Count} repository(ies) have no live pin and are not in this view ({string.Join(", ", unqualifiedOnly.Order(StringComparer.Ordinal))}) — {UnqualifiedOnlyNote}");
        var pegs = LoadPegs(o.MasterPegs, o.EstatePegs);
        var repoTfms = LoadRepoTfms(o.FixtureDir); // the lockfile channel: where a repo's TFMs are actually evidenced
        // A pin applies to EVERY framework its repo targets: each fact expands into one row per
        // evidenced TFM (the fact's own tfm when present, else all of the repo's lockfile TFMs),
        // so a multi-framework repo appears in each of its groups. A repo with no TFM evidence
        // lands in the explicit "(tfm-unknown)" group — visible, never dropped (the rev3 law).
        var groups = new SortedDictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var g in evidence!.Facts
            .SelectMany(f => f.Tfm is { Length: > 0 }
                    ? new[] { f.Tfm.Trim() }
                    : repoTfms.TryGetValue(f.Repo, out var lt) && lt.Count > 0 ? lt.ToArray() : new[] { "(tfm-unknown)" },
                (f, tfm) => (Fact: f, Tfm: tfm))
            .GroupBy(x => x.Tfm.ToLowerInvariant())
            .OrderBy(g => g.Key == "(tfm-unknown)" ? "~" : g.Key, StringComparer.Ordinal))
        {
            var rows = new List<Dictionary<string, object?>>();
            foreach (var pkg in g.GroupBy(x => x.Fact.PackageId, PkgComparer.Instance).OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var cache = CompatCache.Load(o.CacheDir, pkg.Key);
                var peg = pegs.TryGetValue(pkg.Key, out var p) ? p : null;
                var pins = pkg.Select(x => x.Fact).Where(f => f.DeclaredConstraint.Length > 0).Select(f => f.DeclaredConstraint).ToList(); // pinCounts display ALL pinned spellings, prerelease included
                var pinCounts = pins.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).ToDictionary(k => k.Key, k => k.Count(), StringComparer.OrdinalIgnoreCase);
                var resolution = Resolve(cache, g.Key == "(tfm-unknown)" ? Array.Empty<string>() : new[] { g.Key }, peg, pinCounts.Keys.ToList());
                rows.Add(new Dictionary<string, object?>
                {
                    ["packageName"] = pkg.Key,
                    ["pinCounts"] = pinCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
                    ["repos"] = pkg.Select(x => x.Fact.Repo).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList(),
                    ["potentialMax"] = resolution.PotentialMax,
                    ["allowedMax"] = resolution.AllowedMax,
                    ["pegged"] = resolution.Pegged,
                    ["peg"] = PegRow(resolution.Peg),
                    ["status"] = resolution.Status,
                    ["licenseShift"] = resolution.LicenseShift,
                    ["note"] = resolution.Note,
                });
            }
            groups[g.Key] = rows;
        }
        var report = new Dictionary<string, object?> { ["schemaVersion"] = "upgrade-plan.v0", ["groups"] = groups };
        return (0, JsonSerializer.Serialize(report, WriteOpts).ReplaceLineEndings("\n") + "\n");
    }

    // the engine's RepoLeaf shape: the last path segment, .git stripped — what the operator
    // calls the repo when the fixture carries full keys
    private static string RepoLeaf(string repo)
    {
        var t2 = repo.TrimEnd('/');
        var cut = t2.LastIndexOfAny(new[] { '/', '\\' });
        var leaf = cut >= 0 ? t2[(cut + 1)..] : t2;
        return leaf.EndsWith(".git", StringComparison.Ordinal) ? leaf[..^4] : leaf;
    }

    // SPEC-021 §2(c): package identity is OrdinalIgnoreCase
    private sealed class PkgComparer : IEqualityComparer<string>
    {
        public static readonly PkgComparer Instance = new();
        public bool Equals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(string s) => StringComparer.OrdinalIgnoreCase.GetHashCode(s);
    }
}
