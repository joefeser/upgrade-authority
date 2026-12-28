using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpgradeAuthority;

// ---- Input models (docs/schemas/input-schemas.md) ----

public sealed class ProducerEvidence
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("externalPackages")] public List<ExternalPackage> ExternalPackages { get; set; } = new();
    [JsonPropertyName("producers")] public List<ProducerEntry> Producers { get; set; } = new();
    // dependency-graph v0 §13A: one row per scan-sourced producer claim, as the scanner emitted it,
    // BEFORE fusion. Null (key absent) on every fixture that has no scan claim — the file keeps its
    // bytes. The planner, registry, drift, audit and the upgrade-plan layer never read it.
    [JsonPropertyName("claims")] public List<ProducerClaim>? Claims { get; set; }
}

// A scan claim before fusion: fusion collapses claims (operator > ci > project) and only the
// project claim carries pack-dependency structure — collapsed entries cannot carry it losslessly.
// The pack-dependency family passes through under the scanner's own names (SPEC-019 §4 precedent:
// upstream evidence is never renamed or rewritten); upstream writes every property as a string, so
// ingest parses the counts and the joined list and the rest stays verbatim.
public sealed class ProducerClaim
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
    [JsonPropertyName("claimProvenance")] public string ClaimProvenance { get; set; } = ""; // ci-defined | project-declared
    [JsonPropertyName("version")] public string? Version { get; set; } // the claim's own version; absent = unevidenced (a template the scan could not resolve)
    [JsonPropertyName("extractorVersion")] public string? ExtractorVersion { get; set; }
    [JsonPropertyName("projectPath")] public string? ProjectPath { get; set; }
    [JsonPropertyName("workflowPath")] public string? WorkflowPath { get; set; }
    [JsonPropertyName("packageIdProvenance")] public string? PackageIdProvenance { get; set; }
    [JsonPropertyName("packageIdSource")] public string? PackageIdSource { get; set; }
    [JsonPropertyName("packSignals")] public string? PackSignals { get; set; }
    [JsonPropertyName("packDependencies")] public List<string>? PackDependencies { get; set; }
    [JsonPropertyName("packDependenciesTruncated")] public bool? PackDependenciesTruncated { get; set; }
    [JsonPropertyName("packDependenciesOmittedCount")] public int? PackDependenciesOmittedCount { get; set; }
    [JsonPropertyName("packDependencyEvidence")] public List<PackDependencyEvidenceRow>? PackDependencyEvidence { get; set; }
    [JsonPropertyName("packDependencyCount")] public int? PackDependencyCount { get; set; }
    [JsonPropertyName("packDependencyUnresolvedCount")] public int? PackDependencyUnresolvedCount { get; set; }
    [JsonPropertyName("packDependencyEvidenceCount")] public int? PackDependencyEvidenceCount { get; set; }
    [JsonPropertyName("packDependencyEvidenceOmittedCount")] public int? PackDependencyEvidenceOmittedCount { get; set; }
    [JsonPropertyName("packDependencyReferenceOmittedCount")] public int? PackDependencyReferenceOmittedCount { get; set; }
    [JsonPropertyName("packDependencyCoverage")] public string? PackDependencyCoverage { get; set; }
    // lossless round-trip: a member this model does not name (a newer scanner's, a sidecar's own)
    // survives the re-serialize instead of being edited away — operator entries are never edited
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

// The scanner's evidence row, member names VERBATIM (upstream serializes a C# record with no naming
// policy: Line, IncludeHash, TargetProjectPath, PackageId, PackageIdSource, PackageIdProvenance,
// TargetStartLine, TargetEndLine). A row with no PackageId is an unattributed reference.
public sealed class PackDependencyEvidenceRow
{
    public int? Line { get; set; }
    public string? IncludeHash { get; set; }
    public string? TargetProjectPath { get; set; }
    public string? PackageId { get; set; }
    public string? PackageIdSource { get; set; }
    public string? PackageIdProvenance { get; set; }
    public int? TargetStartLine { get; set; }
    public int? TargetEndLine { get; set; }
}

public sealed class ExternalPackage
{
    [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class ProducerEntry
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
    [JsonPropertyName("producedVersion")] public string? ProducedVersion { get; set; }
    [JsonPropertyName("publicationStatus")] public string? PublicationStatus { get; set; }
    [JsonPropertyName("evidenceNote")] public string? EvidenceNote { get; set; }
    // SPEC-020 §2: recorded ONCE at fusion time (sidecar ⇒ operator-declared, PackageProduced fact ⇒
    // project-declared, the future tracemap CI fact ⇒ ci-defined). Absent ⇒ the entry predates this
    // spec — classified by the in-band marker (EvidenceNote "tracemap PackageProduced (…)").
    [JsonPropertyName("provenance")] public string? Provenance { get; set; }
}

public sealed class OwnershipFile
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("selfTeamId")] public string SelfTeamId { get; set; } = "";
    [JsonPropertyName("ownerships")] public List<OwnershipEntry> Ownerships { get; set; } = new();
    [JsonPropertyName("mirrors")] public List<MirrorMapping> Mirrors { get; set; } = new();
}

public sealed class MirrorMapping
{
    [JsonPropertyName("canonical")] public string Canonical { get; set; } = "";
    [JsonPropertyName("aliases")] public List<string> Aliases { get; set; } = new();
}

public sealed class OwnershipEntry
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("team")] public string Team { get; set; } = "";
}

public sealed class PackageEvidence
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("facts")] public List<Fact> Facts { get; set; } = new();
    [JsonPropertyName("scanCoverage")] public List<ScanCoverage> ScanCoverage { get; set; } = new();
}

public sealed class Fact
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
    [JsonPropertyName("declaredConstraint")] public string DeclaredConstraint { get; set; } = "";
    [JsonPropertyName("format")] public string Format { get; set; } = "packagereference";
    [JsonPropertyName("constraintSource")] public string ConstraintSource { get; set; } = "Project";
    [JsonPropertyName("tfm")] public string? Tfm { get; set; }
    // SPEC-009 §3a: complete evidence span (each omitted when null) — apply verifies against it.
    [JsonPropertyName("line")] public int? Line { get; set; }
    [JsonPropertyName("endLine")] public int? EndLine { get; set; }
    [JsonPropertyName("projects")] public List<string> Projects { get; set; } = new();
    [JsonPropertyName("commitSha")] public string CommitSha { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    // Declaration eligibility (2026-12-19): is this row EVIDENCE OF MEMBERSHIP (the repo consumes
    // the package) or only edit-site metadata? Ingest writes it on every row (Eligibility below).
    // It is absent on operator-authored evidence (a person asserting a reference) and on files a
    // pre-qualification ingest wrote; readers default those by the file's source.
    [JsonPropertyName("eligibility")] public string? Eligibility { get; set; }
    // TraceMap #1026 (draft PR #1036): what the scan states about the operation at this site —
    // `operation` (Include / Update / Remove / Unknown) and, when it did not qualify the site as a
    // declaration, `operationReason` (modification, guarded, removed, …) with the `guards` it read.
    // Written only for an extractor that states operations; absent on every other row.
    [JsonPropertyName("operation")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Operation { get; set; }
    [JsonPropertyName("operationReason")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OperationReason { get; set; }
    [JsonPropertyName("guards")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Guards { get; set; }
}

// Declaration eligibility — the ONE rule for "does this package-evidence row establish that the
// repo consumes the package?" Ingest decides it; every reader (planner, apply, graph, registry,
// the update layer) asks here, so no surface can re-derive a consumer from an edit site.
//
// Why it exists: legacy project-file scanners collapse <PackageReference Include="X"/> and
// <PackageReference Update="X"/> into one fact with no operation on the row (TraceMap #1026).
// An orphan Update modifies nothing, yet the row is byte-identical to a real reference — so a
// scanner row alone cannot establish consumption. It can when the scanner's contract says the
// row IS an eligible declaration (Ingest.ExplicitDeclaration), or when an independent
// resolved DIRECT dependency corroborates it.
//
// Fail closed: a row with no eligibility in scanner output reads UNQUALIFIED, never a consumer.
// Operator-authored evidence (anything not written by the scanner path) asserts its references
// and stays a declaration — the flattening defect only ever entered through the scanner.
public static class Eligibility
{
    public const string Declared = "declared";           // an explicit eligible declaration
    public const string Corroborated = "corroborated";   // operation not stated by the scanner; a resolved direct dependency establishes membership
    public const string Unqualified = "unqualified";     // neither: edit-site metadata only
    public const string Derived = "derived";             // a central pin: membership is carried by the reference rows citing it

    public const string ScannerSource = "tracemap-ingest";

    // what drift.v1 and audit.v1 call a pin behind an unqualified row, and why it reads unclassified
    // there — one sentence in both reports (audit pins its reason vocabulary exactly)
    public const string UnqualifiedPinEvidence = "declaration-unqualified";
    public const string UnqualifiedPinReason = "declared pin cannot establish consumption: no qualified PackageReference Include evidence";

    // TraceMap #1026 — the project-file extractor version that states the operation on a project
    // PackageReference row, and what the row must say to be an eligible declaration.
    // PROVISIONAL: keyed to draft PR #1036 head b81ecebb (2026-12-20), not to a merged contract.
    // An earlier extractor, a missing qualifier or any other value leaves the row unqualified.
    public const string ProvisionalContractHead = "tracemap draft PR #1036 b81ecebb";
    public const string StatingExtractor = "project-file/0.5.0";
    // TraceMap 200c0fb13 changed producer test flags only. Never infer compatibility by version ordering.
    public static bool StatesOperations(string? extractorVersion)
        => extractorVersion is StatingExtractor or "project-file/0.5.1";

    public static string? StatedDeclaration(string? extractorVersion, IReadOnlyDictionary<string, JsonElement>? properties)
    {
        if (!StatesOperations(extractorVersion) || properties is null) return null;
        return Prop(properties, "operation") == "Include" && Prop(properties, "declarationEligibility") == "declared" ? "include" : null;
    }
    static string? Prop(IReadOnlyDictionary<string, JsonElement> properties, string name)
        => properties.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static string Of(Fact fact, string? source)
    {
        if (!string.IsNullOrEmpty(fact.Eligibility)) return fact.Eligibility!;
        if (!string.Equals(source, ScannerSource, StringComparison.Ordinal)) return Declared;
        // scanner output written before qualification existed: a packages.config entry is always
        // a real reference (that format has no modification operation); nothing else is
        return fact.Format == "packages.config" ? Declared : Unqualified;
    }

    // a row that establishes membership on its own
    public static bool IsConsumerEvidence(Fact fact, string? source) => Of(fact, source) is Declared or Corroborated;

    // ---- one site, several source rows ----
    // Rows from different sources stay separate on disk: a snapshot at another revision, a row per
    // target, an older extractor's row beside a newer one's. A reader sees ONE row per site — the row
    // that states more, at its own revision and target. A row of another revision or target is another
    // site (docs/contracts/ua-dependency-graph-v0.md §25).
    public static (string Repo, string Pkg, string Path, int? Line, string Owner, string Source, string Constraint, string Revision, string Tfm) SiteOf(Fact f)
        => (f.Repo, f.PackageId.ToLowerInvariant(), f.Path, f.Line, f.Format == "packages.config" ? "" : f.Projects.FirstOrDefault() ?? f.Path, f.ConstraintSource, f.DeclaredConstraint, f.CommitSha ?? "", (f.Tfm ?? "").ToLowerInvariant());
    // two rows of one site that say the same thing are one statement, however many times it was scanned
    public static bool SameStatement(Fact a, Fact b)
        => SiteOf(a) == SiteOf(b) && a.Operation == b.Operation && a.Eligibility == b.Eligibility && a.OperationReason == b.OperationReason
           && a.Guards == b.Guards && a.EndLine == b.EndLine && string.Join("\0", a.Projects) == string.Join("\0", b.Projects);
    public static int States(Fact x) => (x.Operation is not null ? 100 : 0) + (x.Eligibility == Declared ? 2 : x.Eligibility == Corroborated ? 1 : 0);
    // how much a row states, then what it says, so the choice never depends on file order
    static string TieBreak(Fact x) => $"{x.OperationReason ?? ""}\0{x.Guards ?? ""}\0{x.EndLine?.ToString() ?? ""}";
    // The rows of one evidence file, one per site, in file order.
    public static List<Fact> StrongestPerSite(IEnumerable<Fact> rows)
    {
        var best = new Dictionary<(string, string, string, int?, string, string, string, string, string), Fact>();
        foreach (var f in rows)
        {
            var key = SiteOf(f);
            if (!best.TryGetValue(key, out var held) || States(f) > States(held) || (States(f) == States(held) && string.CompareOrdinal(TieBreak(f), TieBreak(held)) < 0)) best[key] = f;
        }
        return rows.Where(best.ContainsValue).ToList();
    }

    // The consumer rows of one evidence file: declarations, corroborated rows, and the central
    // pins they cite. Everything else is edit-site metadata (kept on disk, never a consumer).
    public static List<Fact> ConsumerFacts(PackageEvidence evidence)
    {
        var rows = StrongestPerSite(evidence.Facts);
        var cites = rows.Where(f => IsConsumerEvidence(f, evidence.Source))
            .Select(f => (Repo: f.Repo, Pkg: f.PackageId.ToLowerInvariant())).ToHashSet();
        return rows.Where(f => IsConsumerEvidence(f, evidence.Source)
            || (Of(f, evidence.Source) == Derived && f.Format == "cpm" && cites.Contains((f.Repo, f.PackageId.ToLowerInvariant())))).ToList();
    }
}

public sealed class ScanCoverage
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "complete";
    [JsonPropertyName("gaps")] public List<string> Gaps { get; set; } = new();
    [JsonPropertyName("notes")] public List<string>? Notes { get; set; } // SPEC-015: informational (compile health); never affects status
}

public sealed class DeltaFile
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("sourceRepo")] public string SourceRepo { get; set; } = "";
    [JsonPropertyName("sourceCommitSha")] public string SourceCommitSha { get; set; } = "";
    [JsonPropertyName("changes")] public List<DeltaChange> Changes { get; set; } = new();
}

// Operator annotation: repos that are ARCHIVED at their remote (found live 2026-10-22 — the synthetic
// estate's archived consumer was scheduled in a wave with an executable pin edit, but an archived repo
// can never take the PR). Entries may be fixture repo keys OR repo folder names (the leaf of the key);
// both match. Evidence flows unchanged — archived repos keep their classification and rows; only
// wave scheduling is excluded, with a named reason.
public sealed class ArchivedFile
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "archived.v0";
    [JsonPropertyName("repos")] public List<string> Repos { get; set; } = new();
}

public sealed class DeltaChange
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("packageName")] public string PackageName { get; set; } = "";
    [JsonPropertyName("ecosystem")] public string Ecosystem { get; set; } = "";
    [JsonPropertyName("changeType")] public string ChangeType { get; set; } = "";
    [JsonPropertyName("oldVersion")] public string OldVersion { get; set; } = "";
    [JsonPropertyName("newVersion")] public string NewVersion { get; set; } = "";
}

public sealed class LockfileRows
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("rows")] public List<LockRow> Rows { get; set; } = new();

    [JsonIgnore] public bool IsV1 => SchemaVersion == "lockfile-rows.v1";
}

// SPEC-008: multi-repo envelope. Row shape and rules are exactly v1, applied per repo.
public sealed class LockfileRowsV2
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("repos")] public List<LockfileRepo> Repos { get; set; } = new();
}

public sealed class LockfileRepo
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("rows")] public List<LockRow> Rows { get; set; } = new();
}

// The repo target-framework channel (2026-11-13): tracemap emits a TargetFrameworkDeclared
// fact per project — the csproj's own TargetFramework/TargetFrameworks declaration, split per
// framework, cited at the line. This is the TFM evidence for estates WITHOUT lockfiles or
// indexed build output (a csproj PackageReference names no framework, so the facts' own tfm
// field is empty on real estates — the whole reason this channel exists).
public sealed class RepoFrameworksFile
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "repo-frameworks.v0";
    [JsonPropertyName("repos")] public List<RepoFrameworksRepo> Repos { get; set; } = new();
}

public sealed class RepoFrameworksRepo
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("tfms")] public List<string> Tfms { get; set; } = new();
}

public sealed class LockRow
{
    [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "unknown";
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("via")] public string? Via { get; set; }
    [JsonPropertyName("names")] public object? Names { get; set; }
    // SPEC-007: v1 row identity = (repo, lockfile, tfm, packageId). Null on frozen v0 rows.
    [JsonPropertyName("lockfile")] public string? Lockfile { get; set; }
    [JsonPropertyName("tfm")] public string? Tfm { get; set; }
    // SPEC-019 §4: deps.json rows carry their reserved upstream placeholders verbatim —
    // lockfile rows never set it. Joins row identity (SameRow compares it).
    [JsonPropertyName("provenance")] public RowProvenance? Provenance { get; set; }
    // dependency-graph v0 §13C: the upstream lockfile entry's child COUNT (dependencyCount, emitted
    // only when > 0). It is what separates "no children" from "children were bounded out of the
    // fact" — upstream omits dependencyNames when the joined list exceeds its bound. Pass-through
    // detail: the planner never reads it, and it deliberately does NOT join row identity (SPEC-007's
    // SameRow is untouched — loader semantics do not move for a field no planner rule consumes).
    [JsonPropertyName("dependencyCount")] public int? DependencyCount { get; set; }
}

// dependency-graph v0 §13B: the repo-structure channel — projects from ProjectDeclared facts,
// each project's own frameworks from TargetFrameworkDeclared facts, solutions from
// SolutionDeclared facts. An inventory only: NO project-to-solution membership is evidenced
// upstream, so none is carried. Written when a scan holds any of them; absent otherwise.
public sealed class RepoStructureFile
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "repo-structure.v0";
    [JsonPropertyName("repos")] public List<RepoStructureRepo> Repos { get; set; } = new();
}

public sealed class RepoStructureRepo
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("solutions")] public List<string> Solutions { get; set; } = new();
    [JsonPropertyName("projects")] public List<RepoStructureProject> Projects { get; set; } = new();
}

public sealed class RepoStructureProject
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("tfms")] public List<string> Tfms { get; set; } = new();
}

public sealed class RowProvenance
{
    [JsonPropertyName("manifestSha256")] public string ManifestSha256 { get; set; } = "";
    [JsonPropertyName("freshness")] public string Freshness { get; set; } = "unknown";
    [JsonPropertyName("buildCommitSha")] public string BuildCommitSha { get; set; } = "unknown";
}

// SPEC-019 §5.3: the freshness channel — scan-estate computes it (repo access), the fixture carries
// it, the planner gates build-resolved closures on it. Absent file ⇒ conservative.
public sealed class BuildFreshnessFile
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; set; } = "";
    [JsonPropertyName("repos")] public List<BuildFreshnessEntry> Repos { get; set; } = new();
}

public sealed class BuildFreshnessEntry
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("freshness")] public string Freshness { get; set; } = "";
    [JsonPropertyName("basis")] public string? Basis { get; set; }
}

// ---- Plan model (plan.v1), serialized by Canonical in fixed key order ----

public sealed class Plan
{
    public string SchemaVersion = "plan.v1";
    public PlanDelta Delta = new();
    public List<PlanRepo> Repos = new();
    public PlanScope? Scope; // SPEC-017: emitted only when a scope input exists (echo of config, never a coverage claim)
    public List<PlanWave> Waves = new();
    public PlanStop? Stop;
    public PlanUncertainty Uncertainty = new();
}

// SPEC-017 §5: the estate scope echo. outOfScope omitted when empty (exclude-mode with no
// exclude names cannot occur — it validates to no scope); includedCount only in include mode.
public sealed class PlanScope
{
    public string Mode = "exclude";
    public int? IncludedCount;
    public List<string>? OutOfScope;
}

public sealed class PlanDelta
{
    public string PackageName = "", Ecosystem = "", ChangeType = "", OldVersion = "", NewVersion = "";
    public string? Origin;
}

public sealed class PlanRepo
{
    public string Repo = "";
    public string Classification = "";
    public List<string> Reasons = new();
    public string Ownership = "";
    public string ActionType = "";
    public List<string> EvidenceKinds = new();
    public (string Rung, int Corroboration) Confidence = ("declared", 1);
    public List<string>? ScanNotes; // SPEC-015: compile-health notes, emitted only when non-empty
}

public sealed class PlanWave
{
    public int Index;
    public string Status = "ready";
    public string? BlockedOn;
    public string? Condition;
    public List<string> Prerequisites = new();
    public List<PlanUnit> ReleaseUnits = new();
}

public sealed class PlanUnit
{
    public string Repo = "";
    public List<string> Packages = new();
    public string Basis = "assumed-same-repo";
    public List<string>? Notes;
    public SortedDictionary<string, string>? PublicationStatus;
}

public sealed class PlanStop
{
    public string Reason = "";
    public string Detail = "";
    public List<string>? CyclePath;
}

public sealed class PlanUncertainty
{
    public List<PlanContradiction> Contradictions = new();
    public List<PlanGap> Gaps = new();
    public List<PlanFinding>? Findings; // SPEC-007: emitted only when non-empty (like notes/stop)
}

public sealed class PlanFinding
{
    public string Subject = "";
    public string Detail = "";
}

public sealed class PlanContradiction
{
    public string Id = "";
    public string Subject = "";
    public List<(string Repo, string PackageId)> Claims = new();
    public List<string>? DownstreamProvisional;
}

public sealed class PlanGap
{
    public string Subject = "";
    public string Detail = "";
}
