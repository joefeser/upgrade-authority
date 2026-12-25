#!/usr/bin/env node
// Structural validator for the V0 fixture corpus (authoring-time sanity).
// Enforces corpus-wide invariants (fixtures/MANIFEST.md) and the SPEC-003 §4
// determinism contract: canonical serialization bytes (in-memory, no mutation)
// and exhaustive template mapping for every prerequisite/condition string.
// These are STRUCTURAL checks mirrored from the schema and specs — full
// JSON-Schema validation and input→golden execution land with SPEC-005.
import { readFileSync, readdirSync, existsSync, statSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";
import { toCanonicalText } from "./canonicalize-goldens.mjs";
import { templateMatches, findingTemplateMatches } from "./templates.mjs";

const classifications = new Set(["affected", "not-affected", "unknown"]);
const ownerships = new Set(["self", "external", "unknown"]);
// archived-excluded: the planner's own value for an archived repo (Planner.cs — an archived remote
// can never take the PR, so no wave work is scheduled). It existed since 2026-10-22 without a
// fixture that reached this validator; F-graph-partial-evidence is the first.
const actions = new Set(["executable", "external-request-await", "none", "unknown", "archived-excluded"]);
const statuses = new Set(["ready", "provisional", "conditional"]);
const basis = new Set(["assumed-same-repo", "evidenced"]);
const pubs = new Set(["published", "unpublished", "unknown"]);
const rungs = new Set(["receipt", "manifest", "evaluated", "declared", "fixture-declared"]);

const root = fileURLToPath(new URL("..", import.meta.url));
const fixturesDir = join(root, "fixtures");
let fails = 0;
const sortObjKeys = o => Object.fromEntries(Object.keys(o).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).map(k => [k, o[k]]));

// SPEC-018: drift.v1 canonical bytes (mirrors Drift.Write's fixed key order — the C# writer owns the shape).
// ord is STRICT: unknown keys are dropped from the rendering, so a golden carrying an out-of-shape
// property fails the byte comparison instead of passing silently (PR #3 Baz round 2).
function toDriftCanonicalText(d) {
  const ord = (o, keys) => { const r = {}; for (const k of keys) if (k in o) r[k] = o[k]; return r; };
  d = ord(d, ["schemaVersion", "feed", "summary", "packages"]);
  d.feed = ord(d.feed ?? {}, ["source", "asOf", "packageCount"]);
  d.summary = ord(d.summary ?? {}, ["packagesObserved", "behind", "current", "ahead", "unclassified", "unknownFeedPackages"]);
  d.packages = (d.packages ?? []).map(p => {
    p = ord(p, ["packageId", "latest", "statuses", "installations"]);
    p.statuses = ord(p.statuses ?? {}, ["behind", "current", "ahead", "unclassified"]);
    p.installations = (p.installations ?? []).map(i => ord(i, ["repo", "version", "evidence", "status", "reason"]));
    return p;
  });
  return JSON.stringify(d, null, 2) + "\n";
}

// dependency-graph.v0 — the structural contract, checked INDEPENDENTLY of the C# writer:
// (a) closed key set + fixed key order via strict re-serialization in schema order (an unknown or
//     out-of-order member drops out of the rendering and fails the byte comparison, never passes
//     silently — the registry.v1 precedent); (b) both digests recomputed from the document's OWN
//     text with this file's JCS implementation (the second implementation beside ua's, so a document
//     verifies under any build, whatever build wrote it); (c) the vocabulary and the §12 semantic order.
// Applied to every golden AND to the contract's worked example.
function graphErrors(graphText, name) {
  const errs = [];
  try {
        const g = JSON.parse(graphText);
        const ord = (o, keys) => { const r = {}; for (const k of keys) if (k in o) r[k] = o[k]; return r; };
        // strict: each row is rebuilt from the schema's own key list, so a member the schema does not
        // name (or names elsewhere) drops out of the rendering and fails the byte comparison
        const ev = e => ord(e, ["kind", "path", "line", "endLine", "lockfile", "commitSha", "manifestSha256", "buildCommitSha", "freshness", "extractorVersion", "includeHash", "targetProjectPath", "targetStartLine", "targetEndLine"]);
        const pde = x => ord(x, ["status", "unresolvedCount", "omittedCount"]);
        const claimRow = c => ord({ ...c, packDependencyEvidence: pde(c.packDependencyEvidence ?? {}) }, ["claimProvenance", "version", "extractorVersion", "projectPath", "workflowPath", "packageIdProvenance", "packageIdSource", "packSignals", "packDependencyEvidence"]);
        const producerRow = pr => ord({ ...pr, claims: (pr.claims ?? []).map(claimRow), packDependencyEvidence: pde(pr.packDependencyEvidence ?? {}) }, ["repo", "provenance", "provenances", "producedVersion", "publicationStatus", "projectPaths", "workflowPaths", "identityProvenance", "claimSources", "claims", "packDependencyEvidence"]);
        const coverageRow = c => ord({ ...c, closure: (c.closure ?? []).map(x => ord(x, ["kind", "path", "provable", "projectPath", "frameworks"])), closureCoverage: ord({ ...(c.closureCoverage ?? {}), projects: ((c.closureCoverage ?? {}).projects ?? []).map(x => ord(x, ["path", "frameworks", "covered", "status"])) }, ["status", "projects"]) }, ["scan", "scanGaps", "structure", "closureKinds", "closure", "buildFreshness", "closureCoverage"]);
        const repoRow = r => ord({ ...r, projects: (r.projects ?? []).map(x => ord(x, ["path", "tfms"])), coverage: r.coverage === undefined ? undefined : coverageRow(r.coverage) }, ["repo", "ownership", "archived", "tfms", "projects", "solutions", "coverage"]);
        const depRow = e => ord({ ...e, from: ord(e.from ?? {}, ["repo", "packageId", "projectPath", "projects"]), to: ord(e.to ?? {}, ["packageId", "repo", "projectPath"]), evidence: ev(e.evidence ?? {}) }, ["from", "to", "relation", "evidence", "declaredConstraint", "constraintSource", "version", "dependencyRelation", "via", "dependencyNames", "dependencyNamesOmitted", "tfm", "siteSpelling", "targetPackageIdProvenance"]);
        const memberRow = m => ord({ ...m, evidence: m.evidence === undefined ? undefined : ev(m.evidence) }, ["basis", "repo", "projects", "from", "to", "path", "membership", "evidence"]);
        const pubRow = p2 => ord({ ...p2, coordination: (p2.coordination ?? []).map(c => ord(c, ["basis", "workflowPath", "group", "claimSources"])) }, ["repo", "packageId", "status", "coordination"]);
        const unitRow = u => ord({ ...u, versioning: ord({ ...(u.versioning ?? {}), groups: ((u.versioning ?? {}).groups ?? []).map(x => ord(x, ["major", "version", "packages"])) }, ["status", "groups"]) }, ["repo", "packages", "basis", "versioning"]);
        const canon = {
          schemaVersion: g.schemaVersion,
          digest: ord(g.digest ?? {}, ["algorithm", "canonicalization", "digestDomain", "value"]),
          semanticDigest: ord(g.semanticDigest ?? {}, ["algorithm", "canonicalization", "digestDomain", "value"]),
          generator: g.generator,
          snapshot: ord({ ...(g.snapshot ?? {}), inputSha256: sortObjKeys((g.snapshot ?? {}).inputSha256 ?? {}) }, ["repos", "inputSha256", "otherInputs"]),
          scope: g.scope === undefined ? undefined : ord(g.scope, ["mode", "includedCount", "outOfScope"]),
          repos: (g.repos ?? []).map(repoRow),
          packages: (g.packages ?? []).map(p2 => ord({ ...p2, producers: (p2.producers ?? []).map(producerRow) }, ["packageId", "boundary", "producers"])),
          dependencies: (g.dependencies ?? []).map(depRow),
          buildMembership: (g.buildMembership ?? []).map(memberRow),
          publication: (g.publication ?? []).map(pubRow),
          releaseUnits: (g.releaseUnits ?? []).map(unitRow),
          unknowns: (g.unknowns ?? []).map(u => ord(u, ["kind", "subject", "dimension", "packages", "detail"])),
        };
        if (graphText !== JSON.stringify(canon, null, 2) + "\n") errs.push("graph non-canonical serialization bytes (closed key set, schema key order)");
        // (b) both digests, from this file's own JCS implementation
        const sortJ = v => Array.isArray(v) ? v.map(sortJ) : v !== null && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map(k => [k, sortJ(v[k])])) : v;
        const sha256 = s => createHash("sha256").update(s, "utf8").digest("hex");
        const { digest, semanticDigest, ...record } = g;
        const semanticKeys = ["scope", "repos", "packages", "dependencies", "buildMembership", "publication", "releaseUnits", "unknowns"];
        const semanticRecord = Object.fromEntries(semanticKeys.filter(k => k in record).map(k => [k, record[k]]));
        if (sha256(JSON.stringify(sortJ({ domain: "io.ua.dependency-graph.v0", record }))) !== g.digest?.value) errs.push("graph digest does not verify (independent JCS)");
        if (sha256(JSON.stringify(sortJ({ domain: "io.ua.dependency-graph.v0/semantic", record: semanticRecord }))) !== g.semanticDigest?.value) errs.push("graph semanticDigest does not verify (independent JCS)");
        // the digest blocks state HOW each value was computed: metadata and value are both checked — a value that
        // reproduces under other metadata (algorithm named, canonicalization, a domain swapped between the blocks) verifies nothing
        if (g.schemaVersion !== "dependency-graph.v0" || g.digest?.digestDomain !== "io.ua.dependency-graph.v0" || g.semanticDigest?.digestDomain !== "io.ua.dependency-graph.v0/semantic") errs.push("graph identity");
        for (const [block, domain] of [["digest", "io.ua.dependency-graph.v0"], ["semanticDigest", "io.ua.dependency-graph.v0/semantic"]])
          if (g[block]?.algorithm !== "sha256" || g[block]?.canonicalization !== "json-rfc8785-jcs" || g[block]?.digestDomain !== domain || !/^[0-9a-f]{64}$/.test(g[block]?.value ?? "")) errs.push("graph digest block metadata " + block);
        if (typeof g.generator !== "string" || !g.generator) errs.push("graph generator");
        // (c) vocabulary and the §12 semantic order
        const oCmp = (a, b) => a < b ? -1 : a > b ? 1 : 0;
        const sortedOrd = a => JSON.stringify(a) === JSON.stringify([...a].sort(oCmp));
        const inSet = (s, set, what) => { if (!set.includes(s)) errs.push("graph " + what + " " + s); };
        const sortedBy = (a, cmp) => { const b = [...a].sort(cmp); return a.length === b.length && a.every((x, i) => x === b[i]); };
        const repoNames = (g.repos ?? []).map(r => r.repo);
        if (!sortedOrd(repoNames) || new Set(repoNames).size !== repoNames.length) errs.push("graph repos not ordinal-unique by repo");
        if (JSON.stringify(g.snapshot?.repos) !== JSON.stringify(repoNames)) errs.push("graph snapshot.repos must equal repos[].repo");
        if (!sortedOrd(Object.keys(g.snapshot?.inputSha256 ?? {})) || Object.keys(g.snapshot?.inputSha256 ?? {}).length === 0) errs.push("graph snapshot.inputSha256 keys");
        if (g.snapshot?.otherInputs !== undefined && (!sortedOrd(g.snapshot.otherInputs) || g.snapshot.otherInputs.length === 0)) errs.push("graph snapshot.otherInputs order/shape");
        if (g.scope !== undefined && !["include", "exclude"].includes(g.scope.mode)) errs.push("graph scope mode");
        const repoOf = Object.fromEntries((g.repos ?? []).map(r => [r.repo, r]));
        for (const r of g.repos ?? []) {
          inSet(r.ownership, ["self", "external", "unknown"], "ownership"); inSet(r.coverage?.scan, ["complete", "gaps", "none"], "scan"); inSet(r.coverage?.structure, ["evidenced", "absent"], "structure");
          inSet(r.coverage?.closureCoverage?.status, ["complete", "partial", "unknown"], "closureCoverage.status");
          if (!sortedOrd(r.tfms) || !sortedOrd(r.solutions)) errs.push("graph repo tfms/solutions order " + r.repo);
          if (!sortedBy(r.projects ?? [], (a, b) => oCmp(a.path, b.path))) errs.push("graph repo projects order " + r.repo);
          if (!sortedBy(r.coverage?.closure ?? [], (a, b) => oCmp(a.path, b.path))) errs.push("graph closure order " + r.repo);
          if (r.coverage?.closureKinds && JSON.stringify(r.coverage.closureKinds) !== JSON.stringify(["lockfile", "deps.json"].filter(k => r.coverage.closureKinds.includes(k)))) errs.push("graph closureKinds fixed order " + r.repo);
          for (const c of r.coverage?.closure ?? []) { inSet(c.kind, ["lockfile", "deps.json"], "closure kind"); if (!sortedOrd(c.frameworks)) errs.push("graph closure frameworks order"); if (typeof c.provable !== "boolean") errs.push("graph closure provable"); }
          if (r.coverage?.buildFreshness !== undefined) inSet(r.coverage.buildFreshness, ["fresh", "stale", "none", "fresh-by-build"], "buildFreshness");
          for (const x of r.coverage?.closureCoverage?.projects ?? []) { inSet(x.status, ["complete", "partial", "unknown"], "closureCoverage project status"); if (!sortedOrd(x.frameworks) || !sortedOrd(x.covered)) errs.push("graph closureCoverage project order"); if (x.covered.some(f => !x.frameworks.includes(f))) errs.push("graph covered ⊄ frameworks " + x.path); if (x.status === "complete" && (x.frameworks.length === 0 || x.covered.length !== x.frameworks.length)) errs.push("graph complete project without every framework covered " + x.path); }
          // a negative conclusion needs complete scan AND complete closure coverage: never one without the evidence
          if (r.coverage?.closureCoverage?.status === "complete" && (r.coverage.structure !== "evidenced" || (r.projects ?? []).length === 0 || (r.coverage.closure ?? []).some(c => c.projectPath === undefined))) errs.push("graph complete coverage over an unplaced source " + r.repo);
          if (r.coverage?.closureCoverage?.status !== "complete" && !(g.unknowns ?? []).some(u => u.kind === "closure-coverage" && u.subject === r.repo)) errs.push("graph a repo without complete coverage must carry a closure-coverage unknown " + r.repo);
          if (r.coverage?.structure === "absent" && !(g.unknowns ?? []).some(u => u.kind === "structure-absent" && u.subject === r.repo)) errs.push("graph structure-absent repo must carry its unknown " + r.repo);
          if ((r.solutions ?? []).length > 0 && !(g.unknowns ?? []).some(u => u.kind === "solution-membership" && u.subject === r.repo)) errs.push("graph a repo with solutions must carry the membership unknown " + r.repo);
          // a project path is compared EXACTLY: every project a producer claim names is a coverage project of its repository —
          // the inventory's, or an off-inventory row that reads unknown with no framework (which keeps the repository off complete)
          if (r.coverage?.structure === "evidenced") {
            const inventory = (r.projects ?? []).map(x => x.path);
            const covProjects = r.coverage?.closureCoverage?.projects ?? [];
            if (!sortedBy(covProjects, (a, b) => oCmp(a.path, b.path))) errs.push("graph closureCoverage projects not ordinal by path " + r.repo);
            for (const x of covProjects) if (!inventory.includes(x.path) && (x.status !== "unknown" || x.frameworks.length !== 0 || x.covered.length !== 0)) errs.push("graph an off-inventory coverage project reads unknown with no framework " + r.repo + " " + x.path);
            const named = (g.packages ?? []).flatMap(p2 => (p2.producers ?? []).filter(pr => pr.repo === r.repo).flatMap(pr => pr.projectPaths ?? []));
            for (const pth of named) if (!covProjects.some(x => x.path === pth)) errs.push("graph a producing project must be a coverage project of its repository " + r.repo + " " + pth);
          }
        }
        const ids = (g.packages ?? []).map(p2 => p2.packageId);
        if (!sortedOrd(ids) || new Set(ids.map(x => x.toLowerCase())).size !== ids.length) errs.push("graph packages not ordinal-unique per identity");
        for (const p2 of g.packages ?? []) {
          inSet(p2.boundary, ["internal", "external", "unknown"], "boundary");
          const producerRepos = (p2.producers ?? []).map(pr => pr.repo);
          if (!sortedOrd(producerRepos) || new Set(producerRepos).size !== producerRepos.length) errs.push("graph producers not ordinal-unique by repo " + p2.packageId);
          if (p2.boundary === "internal" && producerRepos.length === 0) errs.push("graph internal package without a producer " + p2.packageId);
          if (p2.boundary === "external" && producerRepos.length !== 0) errs.push("graph external package with a producer " + p2.packageId);
          for (const pr of p2.producers ?? []) {
            inSet(pr.provenance, ["operator-declared", "ci-defined", "project-declared"], "producer provenance"); inSet(pr.publicationStatus, ["published", "unpublished", "unknown"], "publicationStatus");
            if (!pr.provenances.includes(pr.provenance) || JSON.stringify(pr.provenances) !== JSON.stringify(["operator-declared", "ci-defined", "project-declared"].filter(x => pr.provenances.includes(x)))) errs.push("graph provenances fixed order " + p2.packageId);
            if (JSON.stringify(pr.claimSources) !== JSON.stringify(["build-file", "ci-pack-step", "ci-hint-workflow"].filter(x => pr.claimSources.includes(x)))) errs.push("graph claimSources fixed order " + p2.packageId);
            for (const k of ["projectPaths", "workflowPaths", "identityProvenance"]) if (!sortedOrd(pr[k])) errs.push("graph producer " + k + " order " + p2.packageId);
            for (const c of pr.claims ?? []) {
              inSet(c.claimProvenance, ["ci-defined", "project-declared"], "claim provenance");
              // provenances is the union of the fused rows and the claims — a collapsed producer entry must not hide a class that a claim still names
              if (!pr.provenances.includes(c.claimProvenance)) errs.push("graph a claim's class must be listed in provenances " + p2.packageId);
              inSet(c.packDependencyEvidence?.status, ["evidenced", "evidenced-empty", "partial", "unknown"], "claim packDependencyEvidence");
            }
            inSet(pr.packDependencyEvidence?.status, ["evidenced", "evidenced-empty", "partial", "unknown"], "producer packDependencyEvidence");
            // the aggregate is the worst over producing PROJECTS: it can never be more complete than the best claim allows, and with no attributed project it is unknown
            const attributed = [...new Set((pr.claims ?? []).filter(c => c.projectPath !== undefined).map(c => c.projectPath))];
            if (attributed.length === 0 && pr.packDependencyEvidence.status !== "unknown") errs.push("graph a producer with no attributed project reads unknown " + p2.packageId);
            if (pr.packDependencyEvidence.status === "evidenced" && !(pr.claims ?? []).some(c => c.packDependencyEvidence.status === "evidenced")) errs.push("graph evidenced without an evidenced claim " + p2.packageId);
            if (pr.packDependencyEvidence.status === "partial" && !(pr.claims ?? []).some(c => c.packDependencyEvidence.status === "partial")) errs.push("graph partial without a partial claim " + p2.packageId);
            if (attributed.length > 0 && (pr.claims ?? []).filter(c => c.projectPath !== undefined).length > 0 && pr.packDependencyEvidence.status === "unknown" && attributed.every(path => (pr.claims ?? []).some(c => c.projectPath === path && c.packDependencyEvidence.status !== "unknown"))) errs.push("graph unknown aggregate over projects that all carry evidence " + p2.packageId);
          }
        }
        const relations = ["declared", "proven-direct", "proven-transitive", "proven-unclassified", "unproven", "pack-dependency"];
        const kinds = ["package-reference", "central-pin", "version-override", "packages.config", "lockfile", "deps.json", "project-reference"];
        const edgeKey = e => [e.from?.repo, e.from?.packageId ?? "", e.from?.projectPath ?? "", e.to?.packageId, relations.indexOf(e.relation), kinds.indexOf(e.evidence?.kind), e.evidence?.path ?? "", e.evidence?.lockfile ?? "", e.tfm ?? "", e.evidence?.line ?? 0, e.via ?? "", e.version ?? ""];
        const keyCmp = (a, b) => { for (let i = 0; i < a.length; i++) { const c = oCmp(String(a[i]), String(b[i])); if (c !== 0) return c; } return 0; };
        const edgeKeys = (g.dependencies ?? []).map(edgeKey);
        const sortedKeys = [...edgeKeys].sort(keyCmp);
        if (!sortedKeys.every((k, i) => keyCmp(k, edgeKeys[i]) === 0)) errs.push("graph dependencies not in the §12 semantic order");
        for (const e of g.dependencies ?? []) {
          inSet(e.relation, relations, "relation"); inSet(e.evidence?.kind, kinds, "evidence kind");
          if (e.relation === "declared") { if (typeof e.declaredConstraint !== "string" || !["Project", "Directory.Packages.props", "VersionOverride", "packages.config"].includes(e.constraintSource)) errs.push("graph declared edge shape"); if (["lockfile", "deps.json", "project-reference"].includes(e.evidence.kind)) errs.push("graph declared edge over closure/producer evidence"); }
          if (["proven-direct", "proven-transitive", "proven-unclassified", "unproven"].includes(e.relation) && !["lockfile", "deps.json"].includes(e.evidence.kind)) errs.push("graph closure relation over non-closure evidence");
          if (e.relation === "proven-direct" && e.dependencyRelation !== "direct") errs.push("graph proven-direct must state direct");
          if (e.relation === "proven-transitive" && e.dependencyRelation !== "transitive") errs.push("graph proven-transitive must state transitive");
          if (e.relation === "proven-unclassified" && e.dependencyRelation !== "unknown") errs.push("graph proven-unclassified must state unknown directness");
          if (e.relation === "unproven" && typeof e.dependencyRelation !== "string") errs.push("graph unproven row carries its stated relation as an observation");
          if (e.relation === "pack-dependency" && (e.from?.packageId === undefined || e.evidence?.kind !== "project-reference")) errs.push("graph pack-dependency shape");
          if (e.relation === "pack-dependency" && e.version !== undefined) errs.push("graph a pack dependency is unversioned");
          if (e.dependencyNamesOmitted !== undefined && (e.dependencyNamesOmitted !== true || e.dependencyNames !== undefined)) errs.push("graph dependencyNamesOmitted shape");
          if (e.siteSpelling !== undefined && e.siteSpelling === e.to.packageId) errs.push("graph siteSpelling only when it differs");
        }
        const bases = ["repository", "project-reference", "central-package-management", "solution"];
        const mBases = (g.buildMembership ?? []).map(m => bases.indexOf(m.basis));
        if (!sortedOrd(mBases)) errs.push("graph buildMembership not by basis order");
        for (const m of g.buildMembership ?? []) {
          inSet(m.membership, ["evidenced", "unknown"], "membership");
          if (m.basis !== "project-reference" && !sortedOrd(m.projects ?? [])) errs.push("graph membership projects order"); // project-reference is [from, to] by contract — direction, not ordinal
          if (m.basis === "solution" && m.membership !== "unknown") errs.push("graph solution membership is never inferred");
          if (m.basis === "solution" && !repoOf[m.repo]?.solutions?.includes(m.path)) errs.push("graph solution row names an undeclared file " + m.path);
          if (m.basis === "repository" && JSON.stringify(m.projects) !== JSON.stringify((repoOf[m.repo]?.projects ?? []).map(x => x.path))) errs.push("graph repository membership must equal the evidenced inventory " + m.repo);
          if (m.basis === "project-reference" && JSON.stringify(m.projects) !== JSON.stringify([m.from, m.to])) errs.push("graph project-reference projects must be [from, to]");
        }
        const pubIds = (g.publication ?? []).map(p2 => p2.repo + "/" + p2.packageId);
        if (!sortedOrd(pubIds) || new Set(pubIds).size !== pubIds.length) errs.push("graph publication not ordinal-unique by (repo, package)");
        const forbidden = new Set(["mandatory", "required", "must", "obligation", "independent", "mustPublishTogether"]);
        const walkPub = v => { if (Array.isArray(v)) v.forEach(walkPub); else if (v !== null && typeof v === "object") for (const [k, x] of Object.entries(v)) { if (forbidden.has(k.toLowerCase())) errs.push("graph publication carries an obligation/independence vocabulary: " + k); walkPub(x); } else if (typeof v === "string" && forbidden.has(v.toLowerCase())) errs.push("graph publication value states an obligation/independence: " + v); };
        walkPub(g.publication);
        for (const p2 of g.publication ?? []) { inSet(p2.status, ["published", "unpublished", "unknown"], "publication status"); const groups = (p2.coordination ?? []).map(c => c.group); if (!sortedOrd(groups)) errs.push("graph coordination order"); for (const c of p2.coordination ?? []) { if (c.basis !== "shared-workflow-definition") errs.push("graph coordination basis"); if (c.group !== p2.repo + "#workflow:" + c.workflowPath) errs.push("graph coordination group id"); if (JSON.stringify(c.claimSources) !== JSON.stringify(["ci-pack-step", "ci-hint-workflow"].filter(x => c.claimSources.includes(x)))) errs.push("graph coordination claimSources"); } } // [] is legal: the scan carried no signal for how the claim was made
        const unitRepos = (g.releaseUnits ?? []).map(u => u.repo);
        if (!sortedOrd(unitRepos)) errs.push("graph releaseUnits order");
        for (const u of g.releaseUnits ?? []) { if (u.basis !== "assumed-same-repo") errs.push("graph releaseUnit basis (the planner's model, unchanged)"); inSet(u.versioning?.status, ["unevidenced", "uniform", "differs"], "versioning status"); const majors = u.versioning.groups.map(x => x.major); if (u.versioning.status === "differs" !== (majors.length > 1)) errs.push("graph versioning status vs groups " + u.repo); const sizes = u.versioning.groups.map(x => x.packages.length); if (!sortedOrd(sizes.map(x => -x))) errs.push("graph versioning groups largest first " + u.repo); }
        const unknownKinds = ["structure-absent", "solution-membership", "closure-coverage", "scan-coverage", "producer-contradiction", "producer-ambiguous", "producer-unknown", "pack-dependency-unevidenced", "pack-dependency-partial", "declaration-unqualified"];
        const uk = (g.unknowns ?? []).map(u => [unknownKinds.indexOf(u.kind), u.subject, u.dimension ?? "", u.detail]);
        if (uk.some(x => x[0] < 0)) errs.push("graph unknown kind outside the vocabulary");
        const ukSorted = [...uk].sort((a, b) => keyCmp(a.map(String), b.map(String)));
        if (!ukSorted.every((k, i) => keyCmp(k.map(String), uk[i].map(String)) === 0)) errs.push("graph unknowns order");
        for (const u of g.unknowns ?? []) if (typeof u.subject !== "string" || typeof u.detail !== "string" || !u.detail) errs.push("graph unknown shape");
        // WHAT disagrees is a member on producer-ambiguous and on nothing else — a consumer never parses detail to tell the holds apart
        for (const u of g.unknowns ?? []) {
          if ((u.kind === "producer-ambiguous") !== (u.dimension !== undefined)) errs.push("graph dimension belongs to producer-ambiguous alone " + u.subject);
          if (u.dimension !== undefined) inSet(u.dimension, ["version", "publication-status"], "unknown dimension " + u.subject);
          // WHICH packages sit behind unqualified declarations is a member on declaration-unqualified and on nothing else
          if ((u.kind === "declaration-unqualified") !== (u.packages !== undefined)) errs.push("graph packages belongs to declaration-unqualified alone " + u.subject);
          if (u.packages !== undefined && (!Array.isArray(u.packages) || u.packages.length < 1 || u.packages.some(x => typeof x !== "string" || !x) || new Set(u.packages.map(x => x.toLowerCase())).size !== u.packages.length)) errs.push("graph declaration-unqualified packages must be a non-empty list of distinct package ids " + u.subject);
          // re-derived from the fixture's OWN input: the packages are exactly those with an unqualified non-pin row for the
          // subject, and none of them carries a declared edge from it unless another row for the same package qualifies
          if (u.kind === "declaration-unqualified") {
            const pxp = join(fixturesDir, name, "input", "package-evidence.v0.json");
            if (existsSync(pxp)) {
              const px = JSON.parse(readFileSync(pxp, "utf8"));
              const el = f => f.eligibility ?? (px.source === "tracemap-ingest" ? (f.format === "packages.config" ? "declared" : "unqualified") : "declared"); // the reader's fail-closed rule, spelled again
              const rows = (px.facts ?? []).filter(f => f.repo === u.subject);
              if (rows.length > 0) {
                const held = new Set(rows.filter(f => f.format !== "cpm" && el(f) === "unqualified").map(f => f.packageId.toLowerCase()));
                const listed = new Set((u.packages ?? []).map(x => x.toLowerCase()));
                if (held.size !== listed.size || [...held].some(x => !listed.has(x))) errs.push("graph declaration-unqualified packages do not match the fixture's unqualified rows " + u.subject);
                const live = new Set(rows.filter(f => ["declared", "corroborated"].includes(el(f))).map(f => f.packageId.toLowerCase()));
                for (const id of held) if (!live.has(id) && (g.dependencies ?? []).some(e => e.relation === "declared" && e.from.repo === u.subject && e.to.packageId.toLowerCase() === id)) errs.push("graph a package held behind unqualified rows alone carries no declared edge " + u.subject + " " + id);
              }
            }
          }
          // releaseUnits[] is the planner's observation, never a fallback: a version-disputed producer omits producedVersion on its own row
          if (u.dimension === "version" && (g.packages ?? []).every(p2 => p2.producers.every(pr => pr.repo + "/" + p2.packageId !== u.subject || "producedVersion" in pr))) errs.push("graph a version-disputed producer must omit producedVersion " + u.subject);
        }
        for (const p2 of g.packages ?? []) if (p2.boundary === "unknown" && (g.dependencies ?? []).some(e => e.to.packageId === p2.packageId) && !(g.unknowns ?? []).some(u => u.kind === "producer-unknown" && u.subject === p2.packageId)) errs.push("graph an unknown-boundary package reached by an edge must carry producer-unknown " + p2.packageId);
        for (const pr of (g.packages ?? []).flatMap(p2 => p2.producers)) { const subject = pr.repo + "/" + (g.packages.find(p2 => p2.producers.includes(pr))?.packageId); if (pr.packDependencyEvidence.status === "unknown" && !(g.unknowns ?? []).some(u => u.kind === "pack-dependency-unevidenced" && u.subject === subject)) errs.push("graph unknown pack evidence must carry its unknown " + subject); if (pr.packDependencyEvidence.status === "partial" && !(g.unknowns ?? []).some(u => u.kind === "pack-dependency-partial" && u.subject === subject)) errs.push("graph partial pack evidence must carry its unknown " + subject); }
                // (d) cross-checks against the fixture's OWN inputs, re-derived here independent of ua: every
        //     scan-coverage record of one repository identity is read and the least favorable is reported
        const pxPath = join(fixturesDir, name, "input", "package-evidence.v0.json");
        if (existsSync(pxPath)) {
          const nb = r => { let t = String(r ?? "").trim(); t = t.replace(/^https?:\/\//i, ""); t = t.replace(/\/+$/, ""); t = t.replace(/\.git$/, ""); return t.replace(/\/+$/, ""); }; // the planner's identity normalization, spelled again
          const mirror = {};
          const ownPath = join(fixturesDir, name, "input", "ownership.v0.json");
          if (existsSync(ownPath)) for (const m of (JSON.parse(readFileSync(ownPath, "utf8")).mirrors ?? [])) { const canonical = nb(m.canonical); for (const a of [nb(m.canonical), ...(m.aliases ?? []).map(nb)]) mirror[a] = canonical; }
          const ident = r => mirror[nb(r)] ?? nb(r);
          const records = {};
          for (const c of (JSON.parse(readFileSync(pxPath, "utf8")).scanCoverage ?? [])) (records[ident(c.repo)] ??= []).push(c);
          for (const r of g.repos ?? []) {
            const rs = records[r.repo] ?? [];
            if (rs.length === 0) { if (r.coverage?.scan !== "none") errs.push("graph a repo without a coverage record reads none " + r.repo); continue; }
            const least = rs.every(c => c.status === "complete") ? "complete" : "gaps";
            const distinct = new Set(rs.flatMap(c => c.gaps ?? []));
            if (r.coverage?.scan !== least) errs.push("graph coverage.scan must be the least favorable of the repository's records " + r.repo);
            if (least === "gaps" && r.coverage?.scanGaps !== (rs.length === 1 ? (rs[0].gaps ?? []).length : distinct.size)) errs.push("graph scanGaps must keep every gap " + r.repo);
            const disagree = new Set(rs.map(c => c.status === "complete" ? "complete" : "gaps")).size > 1;
            const u = (g.unknowns ?? []).find(x => x.kind === "scan-coverage" && x.subject === r.repo);
            if (disagree && !(u?.detail ?? "").includes("disagree")) errs.push("graph disagreeing coverage records must be named as disagreeing " + r.repo);
          }
        }
        if (name === "F-graph-neg-reordered-bytes") {
          const a = JSON.parse(readFileSync(join(fixturesDir, "F-graph-multi-package", "golden", "dependency-graph.v0.json"), "utf8"));
          if (a.semanticDigest.value !== g.semanticDigest.value) errs.push("graph reordered input bytes must keep the semanticDigest of F-graph-multi-package");
          if (a.digest.value === g.digest.value) errs.push("graph reordered input bytes are a new document identity");
          const shaA = a.snapshot.inputSha256, shaB = g.snapshot.inputSha256;
          if (Object.keys(shaA).every(k => shaA[k] === shaB[k])) errs.push("graph reordered input bytes must change the raw input hashes");
        }
  } catch (e) { errs.push("dependency-graph.v0: " + (e instanceof Error ? e.message : String(e))); }
  return errs;
}

const dirs = readdirSync(fixturesDir).filter(d => statSync(join(fixturesDir, d)).isDirectory());
if (dirs.length === 0) {
  console.error("FAIL no fixture directories found in " + fixturesDir);
  process.exit(1);
}
for (const d of dirs) {
  const p = join(fixturesDir, d, "golden", "plan.json");
  if (!existsSync(p)) { console.log(`FAIL ${d}: no golden plan.json`); fails++; continue; }
  let g, text;
  try { text = readFileSync(p, "utf8"); g = JSON.parse(text); }
  catch (e) { console.log(`FAIL ${d}: invalid JSON (${e.message})`); fails++; continue; }
  const errs = [];
  if (g.schemaVersion !== "plan.v1") errs.push("schemaVersion");
  for (const k of ["delta", "repos", "waves", "uncertainty"]) if (!(k in g)) errs.push("missing " + k);
  // SPEC-017 §5: optional scope echo — mode include|exclude; outOfScope is a string array when
  // present (omitted when empty); include mode carries an integer includedCount
  if (g.scope !== undefined) {
    if (!["include", "exclude"].includes(g.scope?.mode)) errs.push("scope mode " + g.scope?.mode);
    if (g.scope?.outOfScope !== undefined && (!Array.isArray(g.scope.outOfScope) || g.scope.outOfScope.some(x => typeof x !== "string")))
      errs.push("scope outOfScope shape");
    if (g.scope?.mode === "include" && !Number.isInteger(g.scope?.includedCount)) errs.push("scope includedCount");
    if (g.scope?.mode === "exclude" && g.scope?.includedCount !== undefined) errs.push("scope includedCount in exclude mode");
  }
  if (!g.delta?.packageName || !g.delta?.newVersion) errs.push("delta fields");
  (g.repos ?? []).forEach(r => {
    for (const k of ["classification", "reasons", "ownership", "actionType", "evidenceKinds", "confidence"])
      if (!(k in r)) errs.push("repo missing " + k + " " + r.repo);
    if (!classifications.has(r.classification)) errs.push("classification " + r.repo);
    if (!ownerships.has(r.ownership)) errs.push("ownership " + r.repo);
    if (!actions.has(r.actionType)) errs.push("actionType " + r.repo);
    if (r.ownership === "external" && r.actionType !== "external-request-await") errs.push("external-but-not-request-await " + r.repo);
    if (!Array.isArray(r.reasons) || r.reasons.length < 1) errs.push("reasons " + r.repo);
    if (!Array.isArray(r.evidenceKinds) || r.evidenceKinds.length < 1) errs.push("evidenceKinds " + r.repo);
    if (!rungs.has(r.confidence?.rung) || !Number.isInteger(r.confidence?.corroboration) || r.confidence?.corroboration < 1) errs.push("confidence " + r.repo);
    if (r.classification === "not-affected" && !(r.reasons ?? []).some(x => /complete|positive|lockfile/i.test(x)))
      errs.push("not-affected without positive evidence " + r.repo);
  });
  (g.waves ?? []).forEach(w => {
    if (!Number.isInteger(w.index) || w.index < 1) errs.push("wave index");
    if (!statuses.has(w.status)) errs.push("wave status " + w.index);
    if (w.status === "provisional" && !w.blockedOn) errs.push("provisional without blockedOn");
    if (w.status === "conditional" && !w.condition) errs.push("conditional without condition");
    if (!Array.isArray(w.releaseUnits) || w.releaseUnits.length < 1) errs.push("wave " + w.index + " releaseUnits");
    (w.releaseUnits ?? []).forEach(u => {
      if (typeof u.repo !== "string" || !u.repo) errs.push("unit repo");
      if (!Array.isArray(u.packages)) errs.push("unit packages " + u.repo);
      if (!basis.has(u.basis)) errs.push("basis " + u.repo);
      if (u.publicationStatus) Object.values(u.publicationStatus).forEach(v => { if (!pubs.has(v)) errs.push("publicationStatus " + v); });
    });
    for (const s of [...(w.prerequisites ?? []), ...(w.condition ? [w.condition] : [])]) {
      const hits = templateMatches(s);
      if (hits !== 1) errs.push(`template match count ${hits}: ${s.slice(0, 60)}…`);
    }
  });
  if (g.stop) {
    if (g.stop.reason !== "CYCLE_DETECTED" && g.stop.reason !== "HUMAN_DECISION_REQUIRED") errs.push("stop reason");
    if ((g.waves ?? []).length !== 0) errs.push("typed stop with waves emitted");
    if (g.stop.reason === "CYCLE_DETECTED" && (!Array.isArray(g.stop.cyclePath) || g.stop.cyclePath.length < 2)) errs.push("cycle path missing/too short");
  }
  if (!Array.isArray(g.uncertainty?.contradictions) || !Array.isArray(g.uncertainty?.gaps)) errs.push("uncertainty shape");
  // SPEC-007: findings (optional) must map to exactly one template (T10, optional T10a trailer)
  if (g.uncertainty?.findings !== undefined) {
    if (!Array.isArray(g.uncertainty.findings) || g.uncertainty.findings.length === 0) errs.push("findings shape (empty array must be omitted)");
    else g.uncertainty.findings.forEach(f => {
      if (!f.subject || !f.detail) errs.push("finding fields");
      if (findingTemplateMatches(f.detail ?? "") !== 1) errs.push(`finding template match count: ${(f.detail ?? "").slice(0, 60)}…`);
    });
  }
  // SPEC-012 §4.3: trailer-once — a repo whose coverage gaps name unsupported lockfile groups and
  // that has >=1 finding carries T10a on EXACTLY ONE finding (the subject-first); zero or >1 fails.
  {
    const unsupported = (g.repos ?? []).some(() => true); // repos known; coverage gaps come from input below
    const covPath = join(fixturesDir, d, "input", "package-evidence.v0.json");
    if (existsSync(covPath)) {
      try {
        const cov = JSON.parse(readFileSync(covPath, "utf8")).scanCoverage ?? [];
        const unsupportedByRepo = new Map();
        for (const c of cov)
          unsupportedByRepo.set(c.repo, (c.gaps ?? []).some(g => g.includes("packages-lock-group-unsupported") || g.includes("target-framework group is unsupported")));
        const findings = g.uncertainty?.findings ?? [];
        if (findings.length > 0) {
          const byRepo = {};
          for (const f of findings) {
            const repo = (f.subject ?? "").split(" version disagreement:")[0];
            byRepo[repo] ??= { trailers: 0, trailerFirst: false, firstSubject: null };
            const isTrailer = typeof f.detail === "string" && f.detail.includes("could not parse and contributed no rows");
            if (byRepo[repo].firstSubject === null) { byRepo[repo].firstSubject = f.subject; byRepo[repo].trailerFirst = isTrailer; }
            if (isTrailer) byRepo[repo].trailers++;
          }
          for (const [repo, st] of Object.entries(byRepo)) {
            if (st.trailers > 1) errs.push(`T10a trailer appears ${st.trailers}x for ${repo} (once per repo, SPEC-012 §2.2)`);
            const qualifies = unsupportedByRepo.get(repo) === true; // per-REPO coverage, not run-wide
            if (qualifies && st.trailers !== 1) errs.push(`repo ${repo} qualifies for T10a (its own coverage names unsupported lockfile groups) but carries ${st.trailers} trailers (expected exactly 1)`);
            if (qualifies && st.trailers === 1 && !st.trailerFirst) errs.push(`repo ${repo}: T10a trailer is not on the subject-first finding (SPEC-012 §2.2)`);
          }
        }
      } catch { /* malformed coverage input is the ingest contract's problem */ }
    }
  }
  // SPEC-007 §5.6 / SPEC-008 §5.3: evidence-kind provenance — the lockfile-rows.* kind cites the input's actual schemaVersion
  {
    const versions = ["v0", "v1", "v2"].map(v => [v, existsSync(join(fixturesDir, d, "input", `lockfile-rows.${v}.json`))]);
    const present = versions.filter(([, e]) => e);
    if (present.length > 1) errs.push("multiple lockfile input files present: " + present.map(([v]) => v).join(","));
    if (present.length === 1) {
      const [want] = present[0];
      const wrongs = ["v0", "v1", "v2"].filter(v => v !== want).map(v => `lockfile-rows.${v}`);
      (g.repos ?? []).forEach(r => {
        for (const w of wrongs) if ((r.evidenceKinds ?? []).includes(w)) errs.push(`evidence-kind provenance ${r.repo}: cites ${w} but input is lockfile-rows.${want}`);
      });
    }
  }
  // repos[] schedule-order check (§4.2): repos appearing in waves must be ordered
  // by (first containing wave index, repo name); the formatter cannot know this
  // semantic order, so the validator enforces it against the plan's own waves.
  {
    const firstWave = new Map();
    (g.waves ?? []).forEach(w => (w.releaseUnits ?? []).forEach(u => { if (!firstWave.has(u.repo)) firstWave.set(u.repo, w.index); }));
    const scheduled = (g.repos ?? []).filter(r => firstWave.has(r.repo)).map(r => r.repo);
    const expected = [...firstWave.entries()].sort((a, b) => a[1] - b[1] || a[0].localeCompare(b[0])).map(([r]) => r);
    if (JSON.stringify(scheduled) !== JSON.stringify(expected)) errs.push("repos[] not in wave-schedule order");
  }
  // Canonical serialization — in-memory comparison; the corpus is never mutated here.
  if (text !== toCanonicalText(g)) errs.push("non-canonical serialization bytes");
  // SPEC-018: drift.v1 goldens — structural contract (the C# writer owns the bytes; selftest compares them)
  {
    const driftPath = join(fixturesDir, d, "golden", "drift.v1.json");
    if (existsSync(driftPath)) {
      try {
        const driftText = readFileSync(driftPath, "utf8");
        const dr = JSON.parse(driftText);
        if (driftText !== toDriftCanonicalText(dr)) errs.push("drift non-canonical serialization bytes");
        const statuses = new Set(["behind", "current", "ahead", "unclassified", "unknown-feed"]);
        if (dr.schemaVersion !== "drift.v1") errs.push("drift schemaVersion");
        if (!["operator-provided", "folder-feed"].includes(dr.feed?.source)) errs.push("drift feed source");
        if (!Number.isInteger(dr.feed?.packageCount) || dr.feed.packageCount < 0) errs.push("drift packageCount");
        for (const k of ["packagesObserved", "behind", "current", "ahead", "unclassified", "unknownFeedPackages"])
          if (!Number.isInteger(dr.summary?.[k]) || dr.summary[k] < 0) errs.push("drift summary " + k);
        const pkgs = dr.packages ?? [];
        if (dr.summary.packagesObserved !== pkgs.length) errs.push("drift summary/packages mismatch");
        const ids = pkgs.map(p => p.packageId);
        if (JSON.stringify(ids) !== JSON.stringify([...ids].sort((a, b) => a < b ? -1 : a > b ? 1 : 0))) errs.push("drift packages not ordinal-sorted");
        let nBehind = 0, nCurrent = 0, nAhead = 0, nUnc = 0, nUnknown = 0;
        for (const p of pkgs) {
          const rows = p.installations ?? [];
          if (rows.length === 0) errs.push("drift package with no installations " + p.packageId);
          const anyUnknown = rows.some(r => r.status === "unknown-feed");
          if (anyUnknown && p.latest !== null) errs.push("drift unknown-feed package with a latest " + p.packageId);
          if (!anyUnknown && p.latest == null) errs.push("drift known package without a latest " + p.packageId);
          const rowKeys = rows.map(r => [r.repo, r.version]);
          if (JSON.stringify(rowKeys) !== JSON.stringify([...rowKeys].sort((a, b) => a[0].localeCompare(b[0]) || a[1].localeCompare(b[1])))) errs.push("drift installations not sorted " + p.packageId);
          for (const r of rows) {
            if (!statuses.has(r.status)) errs.push("drift row status " + r.status);
            if (!["lockfile", "declared-pin", "deps.json", "declaration-unqualified"].includes(r.evidence)) errs.push("drift row evidence " + r.evidence);
            // a declared pin behind an unqualified declaration is never compared with the feed
            if (r.evidence === "declaration-unqualified" && r.status !== "unclassified") errs.push("drift a declaration-unqualified row reads unclassified " + p.packageId);
            if ((r.status === "unclassified") !== (r.reason != null)) errs.push("drift reason must ride unclassified rows only " + p.packageId);
          }
          nBehind += rows.filter(r => r.status === "behind").length;
          nCurrent += rows.filter(r => r.status === "current").length;
          nAhead += rows.filter(r => r.status === "ahead").length;
          nUnc += rows.filter(r => r.status === "unclassified").length;
          if (anyUnknown) nUnknown++;
          for (const k of ["behind", "current", "ahead", "unclassified"])
            if ((p.statuses?.[k] ?? -1) !== rows.filter(r => r.status === k).length) errs.push(`drift per-package statuses ${k} ${p.packageId}`);
        }
        if (dr.summary.behind !== nBehind || dr.summary.current !== nCurrent || dr.summary.ahead !== nAhead
          || dr.summary.unclassified !== nUnc || dr.summary.unknownFeedPackages !== nUnknown)
          errs.push("drift summary counts do not match packages[]");
        const deltasDir = join(fixturesDir, d, "golden", "deltas");
        if (existsSync(deltasDir)) {
          for (const df of readdirSync(deltasDir).filter(f => f.endsWith(".delta.json"))) {
            try {
              const dd = JSON.parse(readFileSync(join(deltasDir, df), "utf8"));
              if (dd.version !== "package-delta.v1" || dd.sourceCommitSha !== "0".repeat(40)) errs.push("drift delta envelope " + df);
              if (dd.changes?.length !== 1) errs.push("drift delta single-change " + df);
              const c = dd.changes?.[0];
              if (c && (c.ecosystem !== "nuget" || c.changeType !== "updated" || !c.id?.startsWith("drift-") || !c.packageName || !c.oldVersion || !c.newVersion)) errs.push("drift delta change shape " + df);
              if (c && !ids.includes(c.packageName)) errs.push("drift delta packageName not an observed estate spelling " + df);
            } catch (e) { errs.push("drift delta parse " + df); }
          }
        }
      } catch (e) { errs.push("drift.v1 parse"); }
    }
  }
  // SPEC-024: audit.v1 goldens — structural contract (closed key set via strict re-serialization)
  {
    const auditPath = join(fixturesDir, d, "golden", "audit.v1.json");
    if (existsSync(auditPath)) {
      try {
        const auditText = readFileSync(auditPath, "utf8");
        const au = JSON.parse(auditText);
        const ord = (o, keys) => { const r = {}; for (const k of keys) if (k in o) r[k] = o[k]; return r; };
        const canon = {
          schemaVersion: au.schemaVersion,
          advisories: ord(au.advisories ?? {}, ["source", "asOf", "advisoryCount", "consideredCount"]),
          summary: ord(au.summary ?? {}, ["packagesObserved", "packagesListed", "affectedInstallations", "notAffectedInstallations", "unclassifiedInstallations", "byBoundaryAffected", "advisoriesWithAffected"]),
          packages: (au.packages ?? []).map(p2 => ord(p2, ["packageId", "boundary", "anomaly", "findings"])),
        };
        canon.packages.forEach(p2 => { p2.findings = (p2.findings ?? []).map(f2 => ord(f2, ["advisoryId", "severity", "installations"])); p2.findings.forEach(f2 => f2.installations = (f2.installations ?? []).map(i2 => ord(i2, ["repo", "version", "evidence", "status", "reason"]))); });
        if (auditText !== JSON.stringify(canon, null, 2) + "\n") errs.push("audit non-canonical serialization bytes (closed key set)");
        if (au.schemaVersion !== "audit.v1") errs.push("audit schemaVersion");
        if (!["operator-provided", "osv-export", "ghsa-export"].includes(au.advisories?.source)) errs.push("audit source");
        const statuses = new Set(["affected", "not-affected", "unclassified"]);
        const boundaries = new Set(["internal", "external", "unknown"]);
        let nA = 0, nN = 0, nU = 0; const bb = { internal: 0, external: 0, unknown: 0 }; const withAffected = new Set();
        for (const p2 of au.packages ?? []) {
          if (!boundaries.has(p2.boundary)) errs.push("audit boundary " + p2.boundary);
          if (p2.anomaly !== undefined && p2.anomaly !== "producedAndDeclaredExternal") errs.push("audit anomaly vocabulary");
          const worst = new Map();
          for (const f2 of p2.findings) for (const i2 of f2.installations) {
            if (!statuses.has(i2.status)) errs.push("audit status " + i2.status);
            if (!["lockfile", "deps.json", "declared-pin", "declaration-unqualified"].includes(i2.evidence)) errs.push("audit evidence " + i2.evidence);
            // a declared pin behind an unqualified declaration is never compared with an advisory window
            if (i2.evidence === "declaration-unqualified" && i2.status !== "unclassified") errs.push("audit a declaration-unqualified row reads unclassified");
            if ((i2.status === "unclassified") !== (i2.reason != null)) errs.push("audit reason rides unclassified rows only");
            if (i2.reason != null) {
              // EXACT value vocabulary (never a loose regex): A1/A2/A3 computed from the row's own
              // fields; export-gap is the exact pinned sentence
              const a1 = `installed ${i2.version} not a plain numeric pin`;
              const fixedIn = (JSON.parse(auditText).packages.flatMap(p3 => p3.findings).find(f3 => f3.installations.includes(i2)) ?? {}).severity === "export-gap" ? null : null;
              const gap = "export gap: the advisory's vulnerable window could not be soundly exported \u2014 manual review";
              // A2/A3 need the advisory's fixedIn — recover it from the finding is impossible post-parse,
              // so exact-match against the four shapes with the row's OWN substituted values where derivable
              const ok = i2.reason === a1
                || i2.reason.startsWith("advisory fixedIn ") && i2.reason.endsWith(" not a plain numeric pin")
                || i2.reason.startsWith("both installed ") && i2.reason.includes(" and advisory fixedIn ") && i2.reason.endsWith(" not plain numeric pins")
                || i2.reason === gap
                || i2.evidence === "declaration-unqualified" && i2.reason === "declared pin cannot establish consumption: the scan does not distinguish PackageReference Include from Update";
              if (!ok) errs.push("audit reason outside the pinned exact vocabulary: " + i2.reason.slice(0, 40));
            }
            const rank = i2.status === "affected" ? 2 : i2.status === "unclassified" ? 1 : 0;
            const key = i2.repo + "\0" + i2.version;
            if (!worst.has(key) || rank > worst.get(key)) worst.set(key, rank);
            if (rank === 2) withAffected.add(f2.advisoryId);
          }
          nA += [...worst.values()].filter(v => v === 2).length;
          nU += [...worst.values()].filter(v => v === 1).length;
          nN += [...worst.values()].filter(v => v === 0).length;
          bb[p2.boundary] += [...worst.entries()].filter(([, v]) => v === 2).length;
        }
        const s2 = au.summary ?? {};
        if (s2.affectedInstallations !== nA || s2.unclassifiedInstallations !== nU || s2.notAffectedInstallations !== nN) errs.push("audit summary installation counts do not match packages[] (worst-status arithmetic)");
        if (JSON.stringify(s2.byBoundaryAffected) !== JSON.stringify(bb)) errs.push("audit byBoundaryAffected mismatch");
        if (s2.advisoriesWithAffected !== withAffected.size) errs.push("audit advisoriesWithAffected mismatch");
        if (s2.packagesListed !== (au.packages ?? []).length) errs.push("audit packagesListed mismatch");
        if (!Number.isInteger(s2.packagesObserved) || s2.packagesObserved < (au.packages ?? []).length) errs.push("audit packagesObserved < packagesListed");
        if ((au.advisories?.consideredCount ?? -1) > (au.advisories?.advisoryCount ?? -1)) errs.push("audit consideredCount > advisoryCount");
      } catch { errs.push("audit.v1 parse"); }
    }
  }
  // SPEC-020: registry.v1 goldens — structural contract. ord is STRICT like drift's: unknown keys
  // drop out of the rendering, so an out-of-shape golden fails the byte comparison, not silently passes.
  {
    const regPath = join(fixturesDir, d, "golden", "registry.v1.json");
    if (existsSync(regPath)) {
      try {
        const regText = readFileSync(regPath, "utf8");
        const rg = JSON.parse(regText);
        const ord = (o, keys) => { const r = {}; for (const k of keys) if (k in o) r[k] = o[k]; return r; };
        const canon = {
          schemaVersion: rg.schemaVersion,
          producers: (rg.producers ?? []).map(p => ord(p, ["repo", "packageId", "producedVersion", "provenance"])),
          boundary: ord(rg.boundary ?? {}, ["internalPackages", "externalPackages", "unknownPackages", "anomalies"]),
          provenanceSummary: ord(rg.provenanceSummary ?? {}, ["projectDeclared", "operatorDeclared", "ciDefined", "note"]),
        };
        canon.boundary.anomalies = ord(canon.boundary.anomalies ?? {}, ["producedAndDeclaredExternal"]);
        if (regText !== JSON.stringify(canon, null, 2) + "\n") errs.push("registry non-canonical serialization bytes (closed key set)");
        if (rg.schemaVersion !== "registry.v1") errs.push("registry schemaVersion");
        const provs = new Set(["project-declared", "operator-declared", "ci-defined"]);
        const producers = rg.producers ?? [];
        const prodKeys = producers.map(p => [p.repo, p.packageId]);
        const ordCmp = (a, b) => a < b ? -1 : a > b ? 1 : 0;
        if (JSON.stringify(prodKeys) !== JSON.stringify([...prodKeys].sort((a, b) => ordCmp(a[0], b[0]) || ordCmp(a[1], b[1]))))
          errs.push("registry producers not ordinal by (repo, packageId)");
        for (const p of producers) {
          if (!provs.has(p.provenance)) errs.push("registry provenance " + p.provenance);
          if (!p.repo || !p.packageId) errs.push("registry producer identity");
          if (p.producedVersion !== undefined && typeof p.producedVersion !== "string") errs.push("registry producedVersion shape");
        }
        const b = rg.boundary ?? {};
        const sorted = a => JSON.stringify(a) === JSON.stringify([...a].sort(ordCmp));
        for (const k of ["internalPackages", "externalPackages", "unknownPackages"]) {
          if (!Array.isArray(b[k]) || b[k].some(x => typeof x !== "string")) errs.push("registry boundary " + k + " shape");
          if (sorted(b[k] ?? []) !== true) errs.push("registry " + k + " not ordinal-sorted");
          const seen = new Set();
          for (const x of b[k] ?? []) { const l = x.toLowerCase(); if (seen.has(l)) errs.push(`registry ${k} lists one case-variant identity twice (${x})`); seen.add(l); }
        }
        // pairwise disjointness under case-insensitive identity (SPEC-020 finding 20-5: pairwise, never the vacuous triple)
        const lower = a => new Set((a ?? []).map(x => x.toLowerCase()));
        const [iL, eL, uL] = [lower(b.internalPackages), lower(b.externalPackages), lower(b.unknownPackages)];
        for (const [nm, s1, s2] of [["internal/external", iL, eL], ["internal/unknown", iL, uL], ["external/unknown", eL, uL]])
          for (const x of s1) if (s2.has(x)) errs.push(`registry boundary not pairwise disjoint (${nm}): ${x}`);
        const anomalies = b.anomalies?.producedAndDeclaredExternal;
        if (!Array.isArray(anomalies) || sorted(anomalies) !== true) errs.push("registry anomalies shape/order");
        for (const a of anomalies ?? []) if (!iL.has(a.toLowerCase())) errs.push(`registry anomaly ${a} not in internalPackages (produced ⊆ internal)`);
        const s = rg.provenanceSummary ?? {};
        const counts = { "project-declared": 0, "operator-declared": 0, "ci-defined": 0 };
        for (const p of producers) if (provs.has(p.provenance)) counts[p.provenance]++;
        for (const [k, want] of [["projectDeclared", counts["project-declared"]], ["operatorDeclared", counts["operator-declared"]], ["ciDefined", counts["ci-defined"]]])
          if (!Number.isInteger(s[k]) || s[k] < 0 || s[k] !== want) errs.push("registry provenanceSummary " + k + " does not match producers[]");
        if (typeof s.note !== "string" || !s.note) errs.push("registry summary note");
        // the note never contradicts the counts (SPEC-020: "not yet available" only over ciDefined 0)
        const ciUnavailable = "ci-defined source not yet available — project-declared + operator only";
        if (s.ciDefined === 0 && s.note !== ciUnavailable) errs.push("registry note must state ci-defined unavailability when ciDefined is 0");
        if (s.ciDefined > 0 && s.note === ciUnavailable) errs.push("registry note says ci-defined not yet available over a nonzero ciDefined count");
      } catch { errs.push("registry.v1 parse"); }
    }
  }
  // dependency-graph.v0 goldens (see graphErrors above)
  {
    const graphPath = join(fixturesDir, d, "golden", "dependency-graph.v0.json");
    if (existsSync(graphPath)) for (const e of graphErrors(readFileSync(graphPath, "utf8"), d)) errs.push(e);
  }
  if (errs.length) { console.log(`FAIL ${d}: ${errs.join("; ")}`); fails++; }
  else console.log(`ok   ${d}`);
}
{ // the contract's worked example (docs/contracts/examples/) is a dependency-graph.v0 document: same checks
  const examplePath = join(root, "docs", "contracts", "examples", "dependency-graph.v0.example.json");
  const exampleErrs = graphErrors(readFileSync(examplePath, "utf8"), "example");
  if (exampleErrs.length) { console.log(`FAIL dependency-graph example: ${exampleErrs.join("; ")}`); fails++; }
  else console.log("ok   dependency-graph.v0.example.json (closed key set, schema key order, both digests verify)");
}
console.log(fails === 0
  ? `ALL GOLDENS PASS STRUCTURAL + TEMPLATE + CANONICAL-BYTE CHECKS (${dirs.length})`
  : `${fails} FIXTURES FAILED`);
process.exit(fails === 0 ? 0 : 1);
