using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace UpgradeAuthority;

// ua — V0 impact-plan CLI (SPEC-000..003). Local-first, offline, zero packages.
//   ua plan <fixture-dir>          emit canonical plan.json to stdout
//   ua selftest [fixtures-root]    run the golden corpus (byte-exact), the
//                                  input-permutation case, and the multi-change
//                                  rejection case. Exit 1 on any failure.
public static class Program
{
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static int Main(string[] args)
    {
        Redact.RedactingWriter? outWriter = null;
        Redact.RedactingWriter? errWriter = null;
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);

            // SPEC-016: --sanitized (global, usable anywhere) — redacts console streams for shareable
            // diagnostics; canonical artifact writes (plan/report stdout) bypass the redactor.
            if (Array.IndexOf(args, "--sanitized") >= 0)
            {
                args = args.Where(a => a != "--sanitized").ToArray();
                Redact.Enable(Environment.GetEnvironmentVariable("UA_REDACT"));
                var originalOut = Console.Out;
                var originalErr = Console.Error;
                outWriter = new Redact.RedactingWriter(originalOut, () => false);
                errWriter = new Redact.RedactingWriter(originalErr, () => false);
                Console.SetOut(outWriter);
                Console.SetError(errWriter);
                Console.Error.WriteLine("note: sanitized output enabled — paths→[path:…], non-allowlisted URLs/hosts→[url#/host#…]; file artifacts are NOT transformed");
            }

            if (args.Length >= 2 && args[0] == "plan")
            {
                // SPEC-017 §6: --out writes canonical bytes directly (PS 5.1 redirection mangles UTF-8)
                int? badFlag = ValueFlagError(args, "--out", "-o");
                if (badFlag is not null) { Console.Error.WriteLine($"error: {args[badFlag.Value]} requires a value"); return 1; }
                var outFile = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var text = Canonical.Write(LoadEngine(args[1]).BuildPlan());
                if (outFile is null) WriteCanonical(() => Console.Write(text), outWriter);
                else WriteArtifactFile(outFile, text);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "report")
            {
                int? badFlagR = ValueFlagError(args, "--out", "-o");
                if (badFlagR is not null) { Console.Error.WriteLine($"error: {args[badFlagR.Value]} requires a value"); return 1; }
                var outFileR = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var planR = LoadEngine(args[1]).BuildPlan();
                var textR = Report.Render(planR);
                if (outFileR is null) WriteCanonical(() => Console.Write(textR), outWriter);
                else WriteArtifactFile(outFileR, textR);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "apply")
            {
                // SPEC-016: apply's stdout (without --out) IS the canonical manifest — same bypass as plan/report
                if (GetOpt(args, "--out") is null && GetOpt(args, "-o") is null && outWriter is not null)
                    outWriter.CanonicalArtifact = true;
                var repoOpt = GetOpt(args, "--repo");
                var outOpt = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                if (repoOpt is not null && outOpt is null) { outWriter?.GetType(); outWriter = outWriter; Console.Error.WriteLine("error: --out <dir> is required with --repo (patches are files)"); return 1; }
                var rcApply = Apply.Run(args[1], repoOpt, outOpt);
                if (outWriter is not null) outWriter.CanonicalArtifact = false;
                return rcApply;
            }
            if (args.Length >= 2 && args[0] == "ownership")
            {
                var sub = args[1];
                var rest = args.Skip(2).ToArray();
                var dirs = rest.TakeWhile(a => !a.StartsWith("--")).ToArray();
                bool Has(string f) => Array.IndexOf(rest, f) >= 0; // position-independent boolean flags
                string? Val(string f) // value flags: next token must exist and not look like an option (any leading hyphen)
                {
                    var i = Array.IndexOf(rest, f);
                    if (i < 0) return null;
                    if (i + 1 >= rest.Length || rest[i + 1].StartsWith('-')) { Console.Error.WriteLine($"error: {f} requires a value"); Environment.Exit(1); }
                    return rest[i + 1];
                }
                var scansRoot = Val("--scans-root");
                var scopeOpt = Val("--scope");
                var outFile = Val("--out") ?? Val("-o");
                if (outFile is null) { Console.Error.WriteLine("error: --out <file> is required"); return 1; }
                if (sub == "init")
                {
                    if (Has("--new-self") || Has("--new-unassigned") || Has("--new-team")) { Console.Error.WriteLine("error: init takes --all-self | --team <t> | --unassigned (not update's --new-* flags)"); return 1; }
                    var self = Val("--self");
                    if (self is null) { Console.Error.WriteLine("error: --self <teamId> is required for init"); return 1; }
                    var modes = new[] { Has("--all-self"), Has("--unassigned"), Val("--team") is not null }.Count(b => b);
                    if (modes != 1) { Console.Error.WriteLine(modes == 0 ? "error: exactly one assignment mode required: --all-self | --team <t> | --unassigned" : "error: contradictory assignment modes — pass exactly one of --all-self | --team <t> | --unassigned"); return 1; }
                    var mode = Has("--all-self") ? "all-self" : Has("--unassigned") ? "unassigned" : "team";
                    return Ownership.Init(dirs, scansRoot, self, mode, Val("--team"), outFile, scopeOpt);
                }
                if (sub == "update")
                {
                    if (Has("--all-self") || Has("--unassigned") || Has("--team") || Has("--self")) { Console.Error.WriteLine("error: update takes --new-self | --new-team <t> | --new-unassigned (not init's flags; selfTeamId comes from --existing and is preserved)"); return 1; }
                    var existing = Val("--existing");
                    if (existing is null) { Console.Error.WriteLine("error: --existing <file> is required for update"); return 1; }
                    var nModes = new[] { Has("--new-self"), Has("--new-unassigned"), Val("--new-team") is not null }.Count(b => b);
                    if (nModes != 1) { Console.Error.WriteLine(nModes == 0 ? "error: exactly one new-repo mode required: --new-self | --new-team <t> | --new-unassigned" : "error: contradictory new-repo modes — pass exactly one"); return 1; }
                    var nmode = Has("--new-self") ? "new-self" : Has("--new-unassigned") ? "new-unassigned" : "new-team";
                    return Ownership.Update(dirs, scansRoot, existing, nmode, Val("--new-team"), "", outFile, scopeOpt); // selfTeamId preserved from --existing
                }
                Console.Error.WriteLine("usage: ua ownership init|update …");
                return 2;
            }
            if (args.Length >= 2 && args[0] == "push")
            {
                var repoOpt = GetOpt(args, "--repo");
                var baseOpt = GetOpt(args, "--base");
                var outOpt = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                if (outOpt is null) { Console.Error.WriteLine("error: --out <dir> is required (the push.v1 report is a file artifact)"); return 1; }
                var dry = Array.IndexOf(args, "--dry-run") >= 0;
                var pr = Array.IndexOf(args, "--pr") >= 0;
                var apiOpt = GetOpt(args, "--github-api");
                if (apiOpt is null && Array.IndexOf(args, "--github-api") >= 0)
                { Console.Error.WriteLine("error: --github-api requires a value (<base-url>)"); return 1; }
                return Push.Run(args[1], repoOpt, baseOpt, outOpt, dry, pr, apiOpt);
            }
            if (args.Length >= 3 && args[0] == "ingest")
            {
                var outDir = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                if (outDir is null) { Console.Error.WriteLine("error: --out <dir> is required"); return 1; }
                var scanDirs = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).ToArray();
                var scansRootOpt = GetOpt(args, "--scans-root");
                if (scansRootOpt is null && Array.IndexOf(args, "--scans-root") >= 0)
                { Console.Error.WriteLine("error: --scans-root requires a value (<dir>)"); return 1; }
                var scopeOpt = GetOpt(args, "--scope");
                if (scopeOpt is null && Array.IndexOf(args, "--scope") >= 0)
                { Console.Error.WriteLine("error: --scope requires a value (<file>)"); return 1; }
                var archivedOpt = GetOpt(args, "--archived");
                if (archivedOpt is null && Array.IndexOf(args, "--archived") >= 0)
                { Console.Error.WriteLine("error: --archived requires a value (<file> — archived.v0.json or a plain one-per-line list written to the fixture input verbatim)"); return 1; }
                return Ingest.Run(scanDirs, outDir, GetOpt(args, "--producer"), GetOpt(args, "--ownership"), GetOpt(args, "--delta"), scansRootOpt, scopeOpt, archivedOpt);
            }
            if (args.Length >= 2 && args[0] == "drift")
            {
                // SPEC-018: outdated discovery — installed inventory vs feed truth → drift.v1 (+ delta candidates)
                foreach (var f in new[] { "--feed", "--folder-feed", "--out", "-o", "--emit-deltas" })
                {
                    int? bad = ValueFlagError(args, f);
                    if (bad is not null) { Console.Error.WriteLine($"error: {args[bad.Value]} requires a value"); return 1; }
                }
                var outFileD = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var (_, canonical, rcD) = Drift.Run(args[1], GetOpt(args, "--feed"), GetOpt(args, "--folder-feed"), GetOpt(args, "--emit-deltas"));
                if (rcD != 0) return rcD;
                if (outFileD is null) WriteCanonical(() => Console.Write(canonical), outWriter);
                else WriteArtifactFile(outFileD, canonical);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "registry")
            {
                // SPEC-020: estate producer registry — the us-vs-the-internet boundary (registry.v1)
                int? badFlagR2 = ValueFlagError(args, "--out", "-o");
                if (badFlagR2 is not null) { Console.Error.WriteLine($"error: {args[badFlagR2.Value]} requires a value"); return 1; }
                var outFileR2 = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var (canonicalR2, rcR2) = Registry.Run(args[1]);
                if (rcR2 != 0) return rcR2;
                if (outFileR2 is null) WriteCanonical(() => Console.Write(canonicalR2), outWriter);
                else WriteArtifactFile(outFileR2, canonicalR2);
                return 0;
            }
            if (args.Length >= 1 && args[0] == "discover-max")
            {
                // the compatibility cache: probe .nupkg files (lib/** = the supported TFMs) into
                // the per-package cache format — docs/UPGRADE-PLAN-DESIGN.md. V1 probe source =
                // a local folder (the drift folder-feed shape); remote feeds ride later.
                // --join-fixture fills usedVersions/usedByRepos/InUse from the fixture's live
                // pins (the estate join); probing NEVER destroys those joins, and the join
                // never rewrites probed records.
                int? badDm = ValueFlagError(args, "--from-folder", "--out", "--package", "--join-fixture", "--feed-url", "--feed-out", "--parallel");
                if (badDm is not null) { Console.Error.WriteLine($"error: {args[badDm.Value]} requires a value"); return 1; }
                var folderDm = GetOpt(args, "--from-folder");
                var joinDm = GetOpt(args, "--join-fixture");
                var feedUrlDm = GetOpt(args, "--feed-url");
                var outDirDm = GetOpt(args, "--out");
                if (outDirDm is null || (folderDm is null && joinDm is null && feedUrlDm is null))
                { Console.Error.WriteLine("error: discover-max requires --out <cache-dir> and at least one of --join-fixture <fixture-dir> / --from-folder <nupkg-dir> / --feed-url <nuget-v3-flat-base>"); return 1; }
                if (joinDm is not null)
                {
                    var rcJoin = Upgrade.Join(outDirDm!, joinDm!);
                    if (rcJoin != 0) return rcJoin;
                }
                if (folderDm is not null)
                {
                    var rcProbe = CompatCache.ProbeFolder(folderDm, outDirDm!, GetOpt(args, "--package"));
                    if (rcProbe != 0) return rcProbe;
                }
                if (feedUrlDm is not null)
                {
                    // the feed path: version lists + candidate nupkg downloads from a NuGet v3
                    // flat container (nuget.org for externals; your Artifactory base for internals)
                    var parallelDm = GetOpt(args, "--parallel");
                    if (parallelDm is not null && (!int.TryParse(parallelDm, out var pN) || pN is < 1 or > 64))
                    { Console.Error.WriteLine("error: --parallel requires a value in 1..64"); return 1; }
                    return CompatCache.ProbeFeed(feedUrlDm, outDirDm!, GetOpt(args, "--package"), GetOpt(args, "--feed-out"), null, parallelDm is null ? 8 : int.Parse(parallelDm)).GetAwaiter().GetResult(); // Main is sync; the loop inside is parallel-async
                }
                return 0;
            }
            if (args.Length >= 1 && args[0] == "update")
            {
                // surface 1 (the daily driver): every live pin in ONE repo → its allowedMax
                // (pegs + compat ceiling per the repo's evidenced TFMs, cross-major in scope,
                // never a downgrade). Plan mode is the default; --apply executes the edits
                // under the apply law (stale/ambiguous refusals, never a guess).
                foreach (var f in new[] { "--repo", "--repos-root", "--cache", "--pegs", "--estate-pegs", "--out", "-o" })
                {
                    int? badU = ValueFlagError(args, f);
                    if (badU is not null) { Console.Error.WriteLine($"error: {args[badU.Value]} requires a value"); return 1; }
                }
                var fixtureU = args.Length >= 2 ? args[1] : null;
                var repoU = GetOpt(args, "--repo");
                var reposRootU = GetOpt(args, "--repos-root");
                var cacheU = GetOpt(args, "--cache");
                var allMax = args.Contains("--all-max");
                if (allMax && repoU is not null)
                { Console.Error.WriteLine("error: --all-max and --repo are mutually exclusive — the batch sweeps every repo, --repo targets one"); return 1; }
                if (fixtureU is null || cacheU is null || (!allMax && repoU is null))
                { Console.Error.WriteLine("error: update requires <fixture-dir>, --cache <dir>, and either --repo <name> or --all-max (--repos-root needed for --apply/--all-max)"); return 1; }
                if (args.Contains("-keep-dot-net") || args.Contains("--keep-dot-net"))
                    Console.Error.WriteLine("note: -keep-dot-net is the only V0 behavior — package pins move, TFMs are never touched");
                if (allMax)
                {
                    var outDirU = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                    if (outDirU is null)
                    { Console.Error.WriteLine("error: --all-max writes one plan per repo — --out <dir> is required"); return 1; }
                    var (rcAll, planned, applied, skipped) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(
                        fixtureU!, reposRootU ?? "", cacheU, GetOpt(args, "--pegs"), GetOpt(args, "--estate-pegs"), args.Contains("--apply"), outDirU));
                    if (rcAll != 0) return rcAll;
                    Console.Error.WriteLine($"all-max done: {planned} repo plan(s) written" + (args.Contains("--apply") ? $", {applied} repo(s) applied" : "") + (skipped.Count > 0 ? $", {skipped.Count} skipped: {string.Join("; ", skipped)}" : ""));
                    return 0;
                }
                var (rcU, textU) = Upgrade.Update(new Upgrade.UpdateOptions(
                    fixtureU, repoU, reposRootU ?? "", cacheU, GetOpt(args, "--pegs"), GetOpt(args, "--estate-pegs"),
                    args.Contains("--apply"), GetOpt(args, "--out") ?? GetOpt(args, "-o"), args.Contains("--update-dot-net"))); // --keep-dot-net IS the V0 behavior; accepted below for muscle memory
                if (rcU != 0) return rcU;
                var outWriterU = outWriter;
                if (GetOpt(args, "--out") is { } outFileU) WriteArtifactFile(outFileU, textU!);
                else WriteCanonical(() => Console.Write(textU), outWriterU);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "upgrade-plan")
            {
                // surface 2 (the estate view): per TFM group × package — pins observed,
                // potentialMax, allowedMax (pegs + compat), status, license-shift flags.
                // Read-only; pegs are the only editable artifact in this layer.
                foreach (var f in new[] { "--cache", "--pegs", "--estate-pegs", "--out", "-o" })
                {
                    int? badV = ValueFlagError(args, f);
                    if (badV is not null) { Console.Error.WriteLine($"error: {args[badV.Value]} requires a value"); return 1; }
                }
                var cacheV = GetOpt(args, "--cache");
                if (cacheV is null)
                { Console.Error.WriteLine("error: upgrade-plan requires --cache <dir>"); return 1; }
                var (rcV, textV) = Upgrade.View(new Upgrade.ViewOptions(args[1], cacheV, GetOpt(args, "--pegs"), GetOpt(args, "--estate-pegs"), GetOpt(args, "--out") ?? GetOpt(args, "-o")));
                if (rcV != 0) return rcV;
                if (GetOpt(args, "--out") is { } outFileV) WriteArtifactFile(outFileV, textV!);
                else WriteCanonical(() => Console.Write(textV), outWriter);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "export-packet")
            {
                // SPEC-023: a plan wave as a HACP v0.3-candidate task packet (the seam slice)
                foreach (var f in new[] { "--wave", "--out", "-o" })
                {
                    int? badP = ValueFlagError(args, f);
                    if (badP is not null) { Console.Error.WriteLine($"error: {args[badP.Value]} requires a value"); return 1; }
                }
                var waveOpt = GetOpt(args, "--wave");
                int waveIndex;
                if (waveOpt is null || !int.TryParse(waveOpt, out waveIndex) || waveIndex < 1)
                { Console.Error.WriteLine("error: --wave <N> is required (the 1-based wave index)"); return 1; }
                var outFileP = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var (canonicalP, rcP) = Packet.Run(args[1], waveIndex);
                if (rcP != 0) return rcP;
                if (outFileP is null) WriteCanonical(() => Console.Write(canonicalP), outWriter);
                else WriteArtifactFile(outFileP, canonicalP);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "audit")
            {
                // SPEC-024: the security-intelligence report (advisory truth x inventory x boundary)
                foreach (var f in new[] { "--advisories", "--out", "-o" })
                {
                    int? badA = ValueFlagError(args, f);
                    if (badA is not null) { Console.Error.WriteLine($"error: {args[badA.Value]} requires a value"); return 1; }
                }
                var outFileA = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var (canonicalA, rcA) = Audit.Run(args[1], GetOpt(args, "--advisories"));
                if (rcA != 0) return rcA;
                if (outFileA is null) WriteCanonical(() => Console.Write(canonicalA), outWriter);
                else WriteArtifactFile(outFileA, canonicalA);
                return 0;
            }
            if (args.Length >= 2 && args[0] == "export-campaign")
            {
                // SPEC-025: every wave's packet + the digest-bound campaign manifest
                int? badM = ValueFlagError(args, "--out", "-o");
                if (badM is not null) { Console.Error.WriteLine($"error: {args[badM.Value]} requires a value"); return 1; }
                var outDirM = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                if (outDirM is null) { Console.Error.WriteLine("error: --out <dir> is required (wave packets + the manifest are files)"); return 1; }
                string manifestText; List<(string File, string Text)> waveFiles; int rcM;
                try { (manifestText, waveFiles, rcM) = Manifest.Run(args[1]); }
                catch (UaException ex) { Console.Error.WriteLine(ex.Message); return 3; }
                if (rcM != 0) return rcM;
                if (waveFiles.Count != waveFiles.Select(w => w.File).Distinct().Count()) return 4; // unreachable; count guard
                // atomic multi-file output: temp sibling + swap (the apply/push precedent)
                var outParentM = Path.GetDirectoryName(Path.GetFullPath(outDirM)) ?? ".";
                var outNameM = Path.GetFileName(Path.GetFullPath(outDirM));
                var tempDirM = Path.Combine(outParentM, "." + outNameM + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    Directory.CreateDirectory(tempDirM);
                    foreach (var (file, text) in waveFiles) File.WriteAllText(Path.Combine(tempDirM, file), text, new System.Text.UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(tempDirM, "campaign-manifest.v1.json"), manifestText, new System.Text.UTF8Encoding(false));
                    var backupM = Path.Combine(outParentM, "." + outNameM + ".old-" + Guid.NewGuid().ToString("N")[..8]);
                    if (Directory.Exists(outDirM)) FsSwap.MoveDir(outDirM, backupM);
                    try { FsSwap.MoveDir(tempDirM, outDirM); }
                    catch { FsSwap.RollbackMove(backupM, outDirM); throw; }
                    FsSwap.TryDeleteDirQuiet(backupM); // installed — old-output cleanup is never fatal
                }
                finally { FsSwap.TryDeleteDirQuiet(tempDirM); }
                Console.Error.WriteLine($"exported: {waveFiles.Count} wave packet(s) + campaign-manifest.v1 -> {outDirM}");
                return 0;
            }
            if (args.Length >= 1 && args[0] == "scan-estate")
            {
                // SPEC-017: one command — repos folder → freshness → cached scans → sidecars → plan → report
                foreach (var f in new[] { "--repos-root", "--out", "-o", "--tracemap", "--scope", "--self", "--delta-package", "--delta-old", "--delta-new", "--worktree-root", "--trunk", "--parallel", "--git-timeout", "--archived", "--ci-hints" })
                {
                    int? bad = ValueFlagError(args, f);
                    if (bad is not null) { Console.Error.WriteLine($"error: {args[bad.Value]} requires a value"); return 1; }
                }
                var reposRoot = GetOpt(args, "--repos-root");
                var outDirE = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var tracemap = GetOpt(args, "--tracemap");
                var scopeOpt = GetOpt(args, "--scope");
                var selfOpt = GetOpt(args, "--self");
                var dP = GetOpt(args, "--delta-package");
                var dO = GetOpt(args, "--delta-old");
                var dN = GetOpt(args, "--delta-new");
                var allowStale = Array.IndexOf(args, "--allow-stale") >= 0;
                var updateCheckouts = Array.IndexOf(args, "--update-checkouts") >= 0;
                var worktreeMode = Array.IndexOf(args, "--worktree") >= 0;
                var buildFlag = Array.IndexOf(args, "--build") >= 0;
                var indexDepsJson = Array.IndexOf(args, "--index-deps-json") >= 0;
                var indexCiProducers = Array.IndexOf(args, "--index-ci-producers") >= 0;
                var parallelOpt = GetOpt(args, "--parallel");
                int parallel = 2;
                if (parallelOpt is not null && (!int.TryParse(parallelOpt, out parallel) || parallel < 1 || parallel > 64))
                { Console.Error.WriteLine("error: --parallel requires a value in 1..64"); return 1; }
                var gitTimeoutOpt = GetOpt(args, "--git-timeout");
                int gitTimeout = ScanEstate.GitTimeoutSeconds;
                if (gitTimeoutOpt is not null && (!int.TryParse(gitTimeoutOpt, out gitTimeout) || gitTimeout < 0))
                { Console.Error.WriteLine("error: --git-timeout requires a value in seconds (0 disables the kill timer)"); return 1; }
                ScanEstate.GitTimeoutSeconds = gitTimeout;
                var excludes = new List<string>();
                for (int i = 0; i < args.Length; i++)
                    if (args[i] == "--exclude") // repeatable tracemap pass-through (folder globs, NOT scope exclusion)
                    {
                        if (i + 1 >= args.Length || args[i + 1].StartsWith('-')) { Console.Error.WriteLine("error: --exclude requires a value (<glob> — a tracemap scan pass-through)"); return 1; }
                        excludes.Add(args[i + 1]); i++;
                    }
                if (reposRoot is null) { Console.Error.WriteLine("error: --repos-root <dir> is required"); return 1; }
                if (outDirE is null) { Console.Error.WriteLine("error: --out <dir> is required (the estate working dir: scans/, sidecars, fixture/, plan.json, report.md)"); return 1; }
                var noFetchFlag = Array.IndexOf(args, "--no-fetch") >= 0;
                var neverFfOrPull = Array.IndexOf(args, "--never-ff-or-pull") >= 0;
                var alwaysWorktree = Array.IndexOf(args, "--always-worktree") >= 0;
                if (alwaysWorktree) worktreeMode = true; // the flag means what it says: implies worktree mode (the worktree+update-checkouts refusal then covers the contradictory pair)
                var rescanOnlyOpt = GetOpt(args, "--rescan-only");
                if (rescanOnlyOpt is null && Array.IndexOf(args, "--rescan-only") >= 0)
                { Console.Error.WriteLine("error: --rescan-only requires a value (<repo folder name>)"); return 1; }
                if (noFetchFlag && rescanOnlyOpt is not null)
                { Console.Error.WriteLine("error: --no-fetch and --rescan-only are mutually exclusive — a one-repo refresh must fetch that repo's origin to know its trunk"); return 1; }
                if (neverFfOrPull && updateCheckouts)
                { Console.Error.WriteLine("error: --never-ff-or-pull and --update-checkouts are contradictory — one never touches the checkout, the other rescues and fast-forwards it in place"); return 1; }
                return ScanEstate.Run(reposRoot, outDirE, tracemap, scopeOpt, selfOpt, allowStale, excludes.ToArray(), dP, dO, dN, null, updateCheckouts, worktreeMode, GetOpt(args, "--worktree-root"), GetOpt(args, "--trunk"), parallel, buildFlag, indexDepsJson, GetOpt(args, "--archived"), indexCiProducers, GetOpt(args, "--ci-hints"), noFetchFlag, rescanOnlyOpt, neverFfOrPull, alwaysWorktree);
            }
            if (args.Length >= 2 && args[0] == "graph")
            {
                // dependency-graph v0: the read-only evidence export for deferral-impact consumers —
                // never plans, never mutates; unknowns are content, not failures
                int? badFlagG = ValueFlagError(args, "--out", "-o");
                if (badFlagG is not null) { Console.Error.WriteLine($"error: {args[badFlagG.Value]} requires a value"); return 1; }
                var outFileG = GetOpt(args, "--out") ?? GetOpt(args, "-o");
                var (canonicalG, rcG) = Graph.Run(args[1]);
                if (rcG != 0) return rcG;
                if (outFileG is null) WriteCanonical(() => Console.Write(canonicalG), outWriter);
                else WriteArtifactFile(outFileG, canonicalG!); // exit 0 means the document is present (Graph.Run's contract)
                return 0;
            }
            if (args.Length >= 1 && args[0] == "selftest") return SelfTest(args.Length > 1 ? args[1] : FindRepoRoot("fixtures"));
                Console.Error.WriteLine("usage: ua plan|report <fixture-dir> [--out <file>] | ua registry <fixture-dir> [--out <file>] | ua graph <fixture-dir> [--out <file>] | ua drift <fixture-dir> (--feed <file> | --folder-feed <dir>) [--emit-deltas <dir>] [--out <file>] | ua audit <fixture-dir> --advisories <file> [--out <file>] | ua export-packet <fixture-dir> --wave <N> [--out <file>] | ua export-campaign <fixture-dir> --out <dir> | ua scan-estate --repos-root <dir> --out <dir> [--tracemap <dll>] [--self <teamId>] [--scope <file>] [--allow-stale] [--update-checkouts] [--worktree [--worktree-root <dir>]] [--always-worktree] [--never-ff-or-pull] [--trunk <branch>] [--index-deps-json] [--build] [--parallel <N>] [--git-timeout <s>] [--archived <file>] [--index-ci-producers] [--ci-hints <file>] [--exclude <glob>]... [--delta-package <id> --delta-old <v> --delta-new <v>] | ua ingest <tracemap-dir>... --out <fixture-dir> [--scans-root <dir>] [--scope <file>] | ua ownership init|update ... [--scope <file>] | ua update <fixture-dir> --repo <name> --cache <dir> [--repos-root <dir>] [--pegs <file>] [--estate-pegs <file>] [--apply] [--out <file>] | ua upgrade-plan <fixture-dir> --cache <dir> [--pegs <file>] [--estate-pegs <file>] [--out <file>] | ua discover-max (--from-folder <dir> | --join-fixture <fixture-dir>) --out <cache-dir> [--package <id>] | ua apply <fixture-dir> [--repo <path>] [--out <dir>] | ua push <fixture-dir> --base <branch> [--repo <path>] [--out <dir>] [--pr] [--dry-run] | ua selftest [fixtures-root]");
            return 2;
        }
        catch (UaException ex) { Console.Error.WriteLine(ex.Message); return 3; }
        catch (Exception ex) { Console.Error.WriteLine($"internal error: {ex.Message}"); return 4; }
        finally
        {
            if (outWriter is not null && errWriter is not null)
            {
                Console.Out.Flush(); Console.Error.Flush();
                Console.SetOut(outWriter.Original);
                Console.SetError(errWriter.Original);
            }
        }
    }

    static void WriteCanonical(Action write, Redact.RedactingWriter? outWriter)
    {
        if (outWriter is not null) outWriter.CanonicalArtifact = true;
        try { write(); }
        finally { if (outWriter is not null) outWriter.CanonicalArtifact = false; }
    }


    // what a run printed on stderr — asserted where a reader's own account of what it refused is the point
    static string StderrOf(Action body)
    {
        var prior = Console.Error; var sw = new StringWriter();
        try { Console.SetError(sw); body(); }
        finally { Console.SetError(prior); }
        return sw.ToString();
    }

    static void ForceDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                // git marks object files (and some dirs) read-only on Windows — clear bottom-up, then delete
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* racing cleanup */ }
                foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                    try { File.SetAttributes(d, FileAttributes.Directory); } catch { /* racing cleanup */ }
                Directory.Delete(dir, true);
                return;
            }
            catch (UnauthorizedAccessException) when (attempt == 0) { System.Threading.Thread.Sleep(300); }
            catch { break; /* fall through to the leftover report below */ }
        }
        if (Directory.Exists(dir)) Console.Error.WriteLine($"warning: selftest scratch dir left behind (OS will scrub): {dir}"); // never silent
    }

    // A checkout of a test is a plain directory. It binds as an immutable tree at the revision the fixture's
    // evidence names (contract §24): the descriptor is written after the test has laid the files out as it wants them.
    internal static void BindSnapshot(string checkoutDir, string fixtureDir, string repo)
    {
        var (revision, why) = LoadEngine(fixtureDir).EvidenceRevision(repo);
        if (revision is null) throw new Exception($"{repo}: {why}");
        CheckoutBinding.WriteSnapshotDescriptor(checkoutDir, repo, revision);
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    // byte-compare failures must be self-explanatory: first differing byte + a context snippet
    // from both files (found on a real Windows machine: the diff was \u0060 vs a raw backtick,
    // invisible without this) — used by the ingest-artifact goldens
    static string FirstByteDiff(string producedPath, string goldenPath)
    {
        if (!File.Exists(producedPath)) return "produced file missing";
        var a = File.ReadAllBytes(producedPath);
        var b = File.ReadAllBytes(goldenPath);
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
            if (a[i] != b[i])
                return $"first diff at byte {i}: produced \"{Snippet(a, i)}\" vs golden \"{Snippet(b, i)}\"";
        return $"common prefix matches; lengths differ: produced {a.Length} vs golden {b.Length}";
        static string Snippet(byte[] bytes, int i) =>
            string.Concat(System.Text.Encoding.UTF8.GetString(bytes[Math.Max(0, i - 30)..Math.Min(bytes.Length, i + 30)])
                .Select(c => char.IsControl(c) ? $"\\u{(int)c:X4}" : c.ToString())); // every control char, not just CR/LF — fixture bytes are untrusted terminal input
    }

    // tracked files under root when git is available (the EOL guard checks the checkout, not artifacts);
    // otherwise walk the tree skipping build-output directories
    static List<string> SelfTestTreeFiles(string root)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(root); psi.ArgumentList.Add("ls-files");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var listed = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            if (p.ExitCode == 0)
            {
                var tracked = listed.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)
                    .Select(l => Path.Combine(root, l)).Where(File.Exists).ToList();
                if (tracked.Count > 0) return tracked;
            }
        }
        catch { /* no git here — fall through to the walk */ }
        var skip = new[] { $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}.vs{Path.DirectorySeparatorChar}" };
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => { var full = Path.GetFullPath(f); return !skip.Any(s => full.Contains(s)); }).ToList();
    }

    static string? GetOpt(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
        return null;
    }

    // SPEC-017 §2: a value flag without a value is a typed error — never a silent fallback
    // (a trailing bare --out must not print the artifact to stdout instead of the file).
    // Returns the index of the first offending flag, or null when every occurrence has a value.
    static int? ValueFlagError(string[] args, params string[] names)
    {
        for (int i = 0; i < args.Length; i++)
            if (names.Contains(args[i]) && (i + 1 >= args.Length || args[i + 1].StartsWith('-')))
                return i;
        return null;
    }

    // SPEC-017 §6: canonical artifact bytes straight to a file — exactly the string stdout
    // carries (UTF-8 no BOM, LF), which is what makes --out files byte-identical to redirected
    // stdout on every shell, PowerShell 5.1 included.
    internal static void WriteArtifactFile(string path, string text)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        // PR9 r1: atomic replace — a truncated write can never masquerade as a complete artifact
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        try { FsSwap.MoveFile(tmp, path); }
        catch { FsSwap.TryDeleteFileQuiet(tmp); throw; }
        Console.Error.WriteLine($"wrote {path}");
    }

    static string FindRepoRoot(string marker)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, marker))) dir = dir.Parent!;
        if (dir is null) throw new UaException($"could not locate '{marker}' above {AppContext.BaseDirectory}");
        return Path.Combine(dir.FullName, marker);
    }

    // `sidecarsRequired: false` is ua update's reading: the per-repository sweep decides from the package rows,
    // so a fixture that carries only them still loads — the producer and ownership files are read when present.
    internal static Engine LoadEngine(string fixtureDir, bool sidecarsRequired = true)
    {
        T Load<T>(string name) where T : class
        {
            var path = Path.Combine(fixtureDir, "input", name);
            if (!File.Exists(path)) throw new UaException($"missing input: {path}");
            try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new UaException($"unparseable input: {path}"); }
            catch (JsonException ex) { throw new UaException($"malformed input {name}: {ex.Message}"); }
        }
        var pe = !sidecarsRequired && !File.Exists(Path.Combine(fixtureDir, "input", "producer-evidence.v0.json")) ? new ProducerEvidence() : Load<ProducerEvidence>("producer-evidence.v0.json");
        var ow = !sidecarsRequired && !File.Exists(Path.Combine(fixtureDir, "input", "ownership.v0.json")) ? new OwnershipFile() : Load<OwnershipFile>("ownership.v0.json");
        var px = Load<PackageEvidence>("package-evidence.v0.json");
        // delta.json is OPTIONAL (estate-first flow): registry/drift/audit never read it — only the
        // campaign commands do, and they refuse with instructions when it's absent
        var deltaPathF = Path.Combine(fixtureDir, "input", "delta.json");
        var delta = File.Exists(deltaPathF)
            ? Load<DeltaFile>("delta.json")
            : new DeltaFile { Version = "package-delta.v1" };
        // SPEC-008: exactly one lockfile input file, any of v0/v1/v2
        var lockFiles = new[] { "lockfile-rows.v2.json", "lockfile-rows.v1.json", "lockfile-rows.v0.json" }
            .Select(n => (name: n, path: Path.Combine(fixtureDir, "input", n))).Where(t => File.Exists(t.path)).ToList();
        if (lockFiles.Count > 1)
            throw new UaException($"malformed input: multiple lockfile inputs present ({string.Join(", ", lockFiles.Select(t => t.name))}) — exactly one is allowed (which one wins must never be implicit)");
        var lockRepos = new List<LockfileRows>();
        if (lockFiles.Count == 1)
        {
            var lf = lockFiles[0];
            string text;
            try { text = File.ReadAllText(lf.path); }
            catch (Exception ex) { throw new UaException($"malformed input {lf.name}: {ex.Message}"); }
            if (lf.name == "lockfile-rows.v2.json")
            {
                LockfileRowsV2? v2;
                try { v2 = JsonSerializer.Deserialize<LockfileRowsV2>(text, Json); }
                catch (JsonException ex) { throw new UaException($"malformed input {lf.name}: {ex.Message}"); }
                if (v2?.SchemaVersion != "lockfile-rows.v2")
                    throw new UaException($"malformed input {lf.name}: unsupported schemaVersion '{v2?.SchemaVersion}' (expected lockfile-rows.v2)");
                if (v2.Repos is null)
                    throw new UaException($"malformed input {lf.name}: repos is null — the repos[] collection is required");
                if (v2.Repos.Count == 0)
                    throw new UaException($"malformed input {lf.name}: empty repos[] — a v2 file with no lockfile rows must not exist at all");
                var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in v2.Repos)
                {
                    if (r is null)
                        throw new UaException($"malformed input {lf.name}: null repos[] element — each entry must be an object");
                    if (r.Rows is null)
                        throw new UaException($"malformed input {lf.name}: repos[] entry '{r.Repo}' has rows: null — use an empty array or omit the entry");
                    if (string.IsNullOrEmpty(r.Repo))
                        throw new UaException($"malformed input {lf.name}: repos[] entry with empty repo — identity is required");
                    if (!seenRepos.Add(r.Repo))
                        throw new UaException($"malformed input {lf.name}: duplicate repos[] entry '{r.Repo}' — one entry per repo (same-repo scan dirs merge at ingest)");
                    var one = new LockfileRows { SchemaVersion = "lockfile-rows.v2", Repo = r.Repo, Rows = r.Rows };
                    ValidateRows(lf.name, one, v1: true);
                    lockRepos.Add(one);
                }
            }
            else
            {
                LockfileRows? parsed;
                try { parsed = JsonSerializer.Deserialize<LockfileRows>(text, Json); }
                catch (JsonException ex) { throw new UaException($"malformed input {lf.name}: {ex.Message}"); }
                lockRepos.Add(ValidateLockfileRows(lf.path, parsed));
            }
        }
        // SPEC-017 §3: optional estate scope — one shared validator (same message as ingest --scope)
        EstateScope? scopeFile = null;
        var scopeInputPath = Path.Combine(fixtureDir, "input", "scope.v0.json");
        if (File.Exists(scopeInputPath))
        {
            var (parsedScope, scopeErr) = Scope.ParseAndValidate(File.ReadAllText(scopeInputPath), "scope.v0.json");
            if (scopeErr is not null) throw new UaException(scopeErr);
            scopeFile = parsedScope;
        }
        // SPEC-019 §5.3: optional per-repo build freshness (the staleness channel). ABSENT = conservative —
        // a deps.json closure alone can never prove not-affected without it.
        BuildFreshnessFile? freshnessFile = null;
        var freshnessInputPath = Path.Combine(fixtureDir, "input", "build-freshness.v0.json");
        if (File.Exists(freshnessInputPath))
        {
            BuildFreshnessFile? parsed;
            try { parsed = JsonSerializer.Deserialize<BuildFreshnessFile>(File.ReadAllText(freshnessInputPath), Json); }
            catch (JsonException ex) { throw new UaException($"malformed input build-freshness.v0.json: {ex.Message}"); }
            if (parsed?.SchemaVersion != "build-freshness.v0")
                throw new UaException($"malformed input build-freshness.v0.json: unsupported schemaVersion '{parsed?.SchemaVersion}' (expected build-freshness.v0)");
            if (parsed.Repos is null)
                throw new UaException("malformed input build-freshness.v0.json: repos is null — a file with no entries must not exist at all");
            var seenFreshness = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var fe in parsed.Repos)
            {
                if (fe is null)
                    throw new UaException("malformed input build-freshness.v0.json: null repos[] element — every entry must be an object");
                if (string.IsNullOrEmpty(fe.Repo))
                    throw new UaException("malformed input build-freshness.v0.json: empty or null repo — every entry needs one"); // C44 r14: null reaches TryGetValue BEFORE the old check and crashes
                if (seenFreshness.TryGetValue(fe.Repo, out var prior))
                {
                    if (prior != fe.Freshness)
                        throw new UaException($"malformed input build-freshness.v0.json: repo '{fe.Repo}' appears twice with conflicting freshness ({prior} and {fe.Freshness}) — the file contradicts itself");
                    continue; // identical duplicate collapses
                }
                seenFreshness[fe.Repo] = fe.Freshness;
                if (fe.Freshness is not ("fresh" or "stale" or "none" or "fresh-by-build"))
                    throw new UaException($"malformed input build-freshness.v0.json: repo '{fe.Repo}' freshness '{fe.Freshness}' not in fresh|stale|none|fresh-by-build");
            }
            freshnessFile = parsed;
        }
        // archived.v0: optional operator annotation (archived repos keep evidence, lose wave scheduling)
        ArchivedFile? archivedFile = null;
        var archivedInputPath = Path.Combine(fixtureDir, "input", "archived.v0.json");
        if (File.Exists(archivedInputPath))
        {
            try { archivedFile = JsonSerializer.Deserialize<ArchivedFile>(File.ReadAllText(archivedInputPath), Json); }
            catch (JsonException ex) { throw new UaException($"malformed input archived.v0.json: {ex.Message}"); }
            if (archivedFile?.SchemaVersion != "archived.v0")
                throw new UaException($"malformed input archived.v0.json: unsupported schemaVersion '{archivedFile?.SchemaVersion}' (expected archived.v0)");
            if (archivedFile.Repos is null)
                throw new UaException("malformed input archived.v0.json: repos is null — a file with no entries must not exist at all");
        }
        // dependency-graph v0 §13B: optional repo-structure channel (project inventory, per-project
        // frameworks, solution files). Read by `ua graph` only — no planner rule consults it, so an
        // absent file changes nothing for plan/apply/registry/drift/audit.
        RepoStructureFile? structureFile = null;
        var structureInputPath = Path.Combine(fixtureDir, "input", "repo-structure.v0.json");
        if (File.Exists(structureInputPath))
        {
            RepoStructureFile? parsed;
            try { parsed = JsonSerializer.Deserialize<RepoStructureFile>(File.ReadAllText(structureInputPath), Json); }
            catch (JsonException ex) { throw new UaException($"malformed input repo-structure.v0.json: {ex.Message}"); }
            if (parsed?.SchemaVersion != "repo-structure.v0")
                throw new UaException($"malformed input repo-structure.v0.json: unsupported schemaVersion '{parsed?.SchemaVersion}' (expected repo-structure.v0)");
            if (parsed.Repos is null)
                throw new UaException("malformed input repo-structure.v0.json: repos is null — a file with no entries must not exist at all");
            if (parsed.Repos.Count == 0)
                throw new UaException("malformed input repo-structure.v0.json: empty repos[] — a repo with no evidenced project or solution has no entry (ingest writes the file only when a scan holds structure)");
            var seenStructure = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sr in parsed.Repos)
            {
                if (sr is null)
                    throw new UaException("malformed input repo-structure.v0.json: null repos[] element — every entry must be an object");
                if (string.IsNullOrEmpty(sr.Repo))
                    throw new UaException("malformed input repo-structure.v0.json: repos[] entry with empty repo — identity is required");
                if (!seenStructure.Add(sr.Repo))
                    throw new UaException($"malformed input repo-structure.v0.json: duplicate repos[] entry '{sr.Repo}' — one entry per repo");
                if (sr.Projects is null || sr.Solutions is null)
                    throw new UaException($"malformed input repo-structure.v0.json: repos[] entry '{sr.Repo}' carries a null projects or solutions collection — use empty arrays or omit the entry");
                var seenPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sp in sr.Projects)
                {
                    if (sp is null)
                        throw new UaException($"malformed input repo-structure.v0.json: null projects[] element under '{sr.Repo}' — every entry must be an object");
                    if (string.IsNullOrEmpty(sp.Path))
                        throw new UaException($"malformed input repo-structure.v0.json: projects[] entry with empty path under '{sr.Repo}' — a project needs its path");
                    if (!seenPaths.Add(sp.Path))
                        throw new UaException($"malformed input repo-structure.v0.json: projects[] entry '{sp.Path}' appears twice under '{sr.Repo}' — one entry per project");
                    if (sp.Tfms is null)
                        throw new UaException($"malformed input repo-structure.v0.json: projects[] entry '{sp.Path}' under '{sr.Repo}' carries null tfms — use an empty array when none was evidenced");
                }
            }
            structureFile = parsed;
        }
        return new Engine(pe, ow, px, delta, lockRepos, scopeFile, freshnessFile, hasDelta: File.Exists(deltaPathF), archived: archivedFile, structure: structureFile);
    }

    // SPEC-007 §7: load-time typed errors — one row per resolution group; v1 rows carry their key fields.
    static LockfileRows ValidateLockfileRows(string path, LockfileRows? lf)
    {
        if (lf is null) throw new UaException($"unparseable input: {path}");
        if (lf.SchemaVersion != "lockfile-rows.v0" && lf.SchemaVersion != "lockfile-rows.v1")
            throw new UaException($"malformed input {Path.GetFileName(path)}: unsupported schemaVersion '{lf.SchemaVersion}' (expected lockfile-rows.v0 or lockfile-rows.v1)");
        bool v1 = lf.SchemaVersion == "lockfile-rows.v1";
        ValidateRows(Path.GetFileName(path), lf, v1);
        return lf;
    }

    // Row rules shared by v1 files and v2 repos[] entries (SPEC-008 §3: row shape and rules are exactly v1).
    static void ValidateRows(string name, LockfileRows lf, bool v1)
    {
        lf.Rows ??= new List<LockRow>();
        var seen = new Dictionary<string, LockRow>();
        foreach (var r in lf.Rows.ToList())
        {
            if (r is null)
                throw new UaException($"malformed input {name}: null rows[] element — each row must be an object");
            if (string.IsNullOrEmpty(r.PackageId))
                throw new UaException($"malformed input {name}: row with empty packageId — a resolution group needs its package identity");
            if (v1 && (r.Lockfile is null || r.Tfm is null))
                throw new UaException($"malformed input {name}: row for '{r.PackageId}' is missing its '{(r.Lockfile is null ? "lockfile" : "tfm")}' key — row identity is (repo, lockfile, tfm, packageId)");
            if (v1 && r.Lockfile == "")
                throw new UaException($"malformed input {name}: row for '{r.PackageId}' has an empty lockfile path — a resolution group needs its lockfile identity (empty tfm is legal, empty lockfile is not)");
            if (r.Provenance is not null && string.IsNullOrEmpty(r.Provenance.ManifestSha256))
                throw new UaException($"malformed input {name}: row for '{r.PackageId}' carries an incomplete provenance (manifestSha256 null/empty) — build-output evidence is all-or-nothing; remove the provenance or supply it fully"); // Baz r14: fail-closed at load, never mid-plan
            var key = v1 ? $"{r.PackageId.ToLowerInvariant()}\0{r.Lockfile}\0{r.Tfm}" : r.PackageId.ToLowerInvariant(); // NuGet ids are case-insensitive (Kiro post-merge hardening): case variants are the same key, and SameRow then rejects them (fields differ)
            if (seen.TryGetValue(key, out var prev))
            {
                if (Ingest.SameRow(prev, r)) { lf.Rows.Remove(r); continue; } // exact duplicate collapses (idempotent)
                throw new UaException($"malformed input {name}: conflicting rows for one resolution group ('{r.PackageId}'{(v1 ? $" in {r.Lockfile} ({r.Tfm})" : "")}) — a single (lockfile, TFM, package) resolution cannot disagree with itself");
            }
            seen[key] = r;
        }
    }

    static int SelfTest(string fixturesRoot)
    {
        int pass = 0, fail = 0;
        foreach (var dir in Directory.GetDirectories(fixturesRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var goldenPath = Path.Combine(dir, "golden", "plan.json");
            if (!File.Exists(goldenPath)) continue;
            var name = Path.GetFileName(dir);
            try
            {
                var actual = Canonical.Write(LoadEngine(dir).BuildPlan());
                var golden = File.ReadAllText(goldenPath);
                var reportPath = Path.Combine(dir, "golden", "report.md");
                if (!File.Exists(reportPath)) { fail++; Console.WriteLine($"FAIL {name}: missing golden report.md"); continue; }
                var plan = LoadEngine(dir).BuildPlan();
                var reportActual = Report.Render(plan);
                var reportGolden = File.ReadAllText(reportPath);
                var planOk = actual == golden;
                var reportOk = new System.Text.UTF8Encoding(false).GetBytes(reportActual).SequenceEqual(File.ReadAllBytes(reportPath));
                if (planOk && reportOk) { Console.WriteLine($"ok   {name}"); pass++; }
                else
                {
                    fail++;
                    if (!planOk) { Console.WriteLine($"FAIL {name} (plan)"); DumpDiff(golden, actual); }
                    if (!reportOk) { Console.WriteLine($"FAIL {name} (report.md)"); DumpDiff(reportGolden, reportActual); }
                }
            }
            catch (Exception ex) { fail++; Console.WriteLine($"FAIL {name}: {ex.Message}"); }
        }

        // permutation case (SPEC-003 §4.2): reversed input declaration order -> identical bytes, for EVERY fixture
        foreach (var dir2 in Directory.GetDirectories(fixturesRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(dir2, "golden", "plan.json"))) continue;
            var name2 = "permutation:" + Path.GetFileName(dir2);
            try
            {
                var baseline = Canonical.Write(LoadEngine(dir2).BuildPlan());
                if (baseline.Contains('\r')) { fail++; Console.WriteLine($"FAIL {name2}: output contains CR"); continue; }
                var scratch = Path.Combine(Path.GetTempPath(), "ua-perm-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(Path.Combine(scratch, "input"));
                foreach (var f in Directory.GetFiles(Path.Combine(dir2, "input"))) File.Copy(f, Path.Combine(scratch, "input", Path.GetFileName(f)));
                foreach (var f in Directory.GetFiles(Path.Combine(scratch, "input")))
                {
                    var doc = JsonDocument.Parse(File.ReadAllText(f));
                    File.WriteAllText(f, CanonicalJson(doc.RootElement));
                }
                var permuted = Canonical.Write(LoadEngine(scratch).BuildPlan());
                Directory.Delete(scratch, true);
                if (permuted == baseline) { Console.WriteLine($"ok   {name2}"); pass++; }
                else { fail++; Console.WriteLine($"FAIL {name2}"); DumpDiff(baseline, permuted); }
            }
            catch (Exception ex) { fail++; Console.WriteLine($"FAIL {name2}: {ex.Message}"); }
        }

        // multi-change rejection case (SPEC-003 §1a)
        try
        {
            var any = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "golden", "plan.json")));
            var scratch = Path.Combine(Path.GetTempPath(), "ua-multi-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(scratch, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(any, "input"))) File.Copy(f, Path.Combine(scratch, "input", Path.GetFileName(f)));
            var dpath = Path.Combine(scratch, "input", "delta.json");
            var delta = JsonSerializer.Deserialize<DeltaFile>(File.ReadAllText(dpath), Json)!;
            delta.Changes.Add(delta.Changes[0]);
            File.WriteAllText(dpath, JsonSerializer.Serialize(delta, Json));
            try { LoadEngine(scratch).BuildPlan(); fail++; Console.WriteLine("FAIL multi-change-rejection (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("exactly one change"))
            { Console.WriteLine("ok   multi-change-rejection"); pass++; }
            Directory.Delete(scratch, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL multi-change-rejection: {ex.Message}"); }

        // lockfile duplicate/conflict rejections (SPEC-007 §7)
        try
        {
            var withLock = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "input", "lockfile-rows.v0.json")));
            var s1 = Path.Combine(Path.GetTempPath(), "ua-v0dup-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(s1, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(withLock, "input"))) File.Copy(f, Path.Combine(s1, "input", Path.GetFileName(f)));
            var l0 = JsonSerializer.Deserialize<LockfileRows>(File.ReadAllText(Path.Combine(s1, "input", "lockfile-rows.v0.json")), Json)!;
            l0.Rows.Add(new LockRow { PackageId = l0.Rows[0].PackageId, Type = l0.Rows[0].Type, Version = "9.9.9" });
            File.WriteAllText(Path.Combine(s1, "input", "lockfile-rows.v0.json"), JsonSerializer.Serialize(l0, Json));
            try { LoadEngine(s1).BuildPlan(); fail++; Console.WriteLine("FAIL v0-duplicate-rejection (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("conflicting rows"))
            { Console.WriteLine("ok   v0-duplicate-rejection"); pass++; }
            Directory.Delete(s1, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL v0-duplicate-rejection: {ex.Message}"); }
        try
        {
            var withLock2 = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "input", "lockfile-rows.v0.json")));
            var s2 = Path.Combine(Path.GetTempPath(), "ua-v1conf-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(s2, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(withLock2, "input"))) File.Copy(f, Path.Combine(s2, "input", Path.GetFileName(f)));
            var l1 = JsonSerializer.Deserialize<LockfileRows>(File.ReadAllText(Path.Combine(s2, "input", "lockfile-rows.v0.json")), Json)!;
            l1.SchemaVersion = "lockfile-rows.v1";
            foreach (var r in l1.Rows) { r.Lockfile = "src/App/packages.lock.json"; r.Tfm = "net8.0"; }
            l1.Rows.Add(new LockRow { PackageId = l1.Rows[0].PackageId, Type = l1.Rows[0].Type, Version = "9.9.9", Lockfile = "src/App/packages.lock.json", Tfm = "net8.0" });
            File.WriteAllText(Path.Combine(s2, "input", "lockfile-rows.v1.json"), JsonSerializer.Serialize(l1, Json));
            File.Delete(Path.Combine(s2, "input", "lockfile-rows.v0.json"));
            try { LoadEngine(s2).BuildPlan(); fail++; Console.WriteLine("FAIL v1-conflict-rejection (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("conflicting rows"))
            { Console.WriteLine("ok   v1-conflict-rejection"); pass++; }
            Directory.Delete(s2, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL v1-conflict-rejection: {ex.Message}"); }
        // case-variant package ids in one resolution group (Kiro post-merge verification): NuGet ids are
        // case-insensitive — same key, differing fields -> typed conflict, never two rows or a silent collapse.
        // Exercised on BOTH paths: Ingest.Run (the detection this hardening guards) and the loader.
        try
        {
            string FactJson(string id) => JsonSerializer.Serialize(new
            {
                factId = "fact-" + id, scanId = "s", repo = "R-cv", commitSha = "c",
                factType = "PackageReferenced", ruleId = "project.file.v1", evidenceTier = "Tier2Structural",
                evidence = new { filePath = "src/A/packages.lock.json", startLine = 1, endLine = 1, snippetHash = (string?)null, extractorId = "NuGetLockfileExtractor", extractorVersion = "nuget-lockfile/0.1.0" },
                properties = new Dictionary<string, object?>
                {
                    ["dependencyGroup"] = "lockfile", ["dependencyRelation"] = "direct", ["ecosystem"] = "nuget",
                    ["lockfilePath"] = "src/A/packages.lock.json", ["manifestKind"] = "packages.lock.json",
                    ["package"] = id, ["packageManager"] = "nuget", ["packageName"] = id,
                    ["resolvedVersion"] = "3.1.1", ["sourceKind"] = "lockfile", ["surfaceKind"] = "package-config",
                    ["targetFramework"] = "net8.0", ["version"] = "3.1.1",
                },
            }, Json);
            var scanDir = Path.Combine(Path.GetTempPath(), "ua-casevar-scan-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(scanDir);
            File.WriteAllText(Path.Combine(scanDir, "facts.ndjson"), FactJson("Serilog") + "\n" + FactJson("serilog") + "\n");
            var ingestOut = Path.Combine(Path.GetTempPath(), "ua-casevar-out-" + Guid.NewGuid().ToString("N")[..8]);
            var rc = Ingest.Run(new[] { scanDir }, ingestOut, null, null, null);
            if (rc == 4) { Console.WriteLine("ok   case-variant-rejection (ingest)"); pass++; }
            else { fail++; Console.WriteLine($"FAIL case-variant-rejection (ingest): exit {rc}, expected 4"); }
            if (Directory.Exists(ingestOut)) Directory.Delete(ingestOut, true);
            Directory.Delete(scanDir, true);

            var withLock3 = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "input", "lockfile-rows.v0.json")));
            var s3 = Path.Combine(Path.GetTempPath(), "ua-casevar-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(s3, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(withLock3, "input"))) File.Copy(f, Path.Combine(s3, "input", Path.GetFileName(f)));
            var l2 = new LockfileRows { SchemaVersion = "lockfile-rows.v1", Repo = "R-cv", Rows = new() };
            l2.Rows.Add(new LockRow { PackageId = "Serilog", Type = "direct", Version = "3.1.1", Lockfile = "src/A/packages.lock.json", Tfm = "net8.0" });
            l2.Rows.Add(new LockRow { PackageId = "serilog", Type = "direct", Version = "3.1.1", Lockfile = "src/A/packages.lock.json", Tfm = "net8.0" });
            File.WriteAllText(Path.Combine(s3, "input", "lockfile-rows.v1.json"), JsonSerializer.Serialize(l2, Json));
            File.Delete(Path.Combine(s3, "input", "lockfile-rows.v0.json"));
            try { LoadEngine(s3).BuildPlan(); fail++; Console.WriteLine("FAIL case-variant-rejection (load) (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("conflicting rows"))
            { Console.WriteLine("ok   case-variant-rejection (load)"); pass++; }
            Directory.Delete(s3, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL case-variant-rejection (load): {ex.Message}"); }

        // end-to-end: real tracemap scan -> ingest -> plan -> report (SPEC-007 §9.7; Kiro's committed svc scan)
        var e2eTmp = Path.Combine(Path.GetTempPath(), "ua-svc-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var rich = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var scan = Path.Combine(rich, "scans", "svc");
            var sidecars = Path.Combine(rich, "sidecars");
            if (!Directory.Exists(scan)) throw new Exception($"committed scan missing: {scan}");
            var tmp = e2eTmp;
            var rc = Ingest.Run(new[] { scan }, tmp,
                Path.Combine(sidecars, "producer-evidence.v0.json"), Path.Combine(sidecars, "ownership.v0.json"), Path.Combine(sidecars, "delta.json"));
            if (rc != 0) throw new Exception($"ingest exited {rc}");
            var plan = LoadEngine(tmp).BuildPlan();
            var svcRepo = plan.Repos.FirstOrDefault(r => r.Repo == "svc") ?? throw new Exception("svc missing from plan");
            if (svcRepo.Classification != "affected") throw new Exception($"svc classification {svcRepo.Classification}");
            if (!svcRepo.EvidenceKinds.Contains("lockfile-rows.v2")) throw new Exception("svc evidence kinds missing lockfile-rows.v2"); // SPEC-008: ingest emits v2 (acceptance 7)
            var subjects = (plan.Uncertainty.Findings ?? new()).Select(f => f.Subject).ToList();
            if (!subjects.Contains("svc version disagreement: Contoso.Core")) throw new Exception("missing Contoso.Core finding");
            if (!subjects.Contains("svc version disagreement: Newtonsoft.Json")) throw new Exception("missing Newtonsoft.Json finding");
            if (subjects.Contains("svc version disagreement: Serilog")) throw new Exception("unexpected Serilog finding");
            var reportText = Report.Render(plan);
            if (!reportText.Contains("### Findings")) throw new Exception("report missing Findings section");
            if (!reportText.Contains("- Version disagreements: 2 — see Uncertainty")) throw new Exception("report missing summary bullet");
            Console.WriteLine("ok   ingest-svc-e2e (real scan, findings + provenance + report)"); pass++;
            Directory.Delete(tmp, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-svc-e2e: {ex.Message}"); }

        // declaration eligibility (TraceMap #1026) — its own method so a red-check can point at these cases alone
        try { DeclarationEligibilitySelfTest(m => { Console.WriteLine("ok   " + m); pass++; }, m => { fail++; Console.WriteLine("FAIL " + m); }); }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL declaration-eligibility-setup: {ex.Message}"); }
        finally { if (Directory.Exists(e2eTmp)) Directory.Delete(e2eTmp, true); }

        // checkout binding and the one reader (contract §24) — counting fakes over a real tree
        try { CheckoutBoundarySelfTest(m => { Console.WriteLine("ok   " + m); pass++; }, m => { fail++; Console.WriteLine("FAIL " + m); }); }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL checkout-boundary-setup: {ex.Message}"); }

        // archived.v0 exclusion (live 2026-10-22: the synthetic estate's archived repo was scheduled in
        // a wave with an executable pin edit — impossible work). Contract: archived repos keep
        // classification/evidence, are excluded from waves, carry action archived-excluded + a named
        // reason; the plain-list carrier (scan-estate --archived shape) wraps into archived.v0.json.
        var archTmp = Path.Combine(Path.GetTempPath(), "ua-arch-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var richA = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var rcA = Ingest.Run(new[] { Path.Combine(richA, "scans", "svc") }, archTmp,
                Path.Combine(richA, "sidecars", "producer-evidence.v0.json"), Path.Combine(richA, "sidecars", "ownership.v0.json"), Path.Combine(richA, "sidecars", "delta.json"));
            if (rcA != 0) throw new Exception($"ingest exited {rcA}");
            var listFile = Path.Combine(archTmp, "archived-list.txt");
            File.WriteAllText(listFile, "# archived at the remote\nsvc\n");
            var rcA2 = Ingest.Run(new[] { Path.Combine(richA, "scans", "svc") }, archTmp,
                Path.Combine(richA, "sidecars", "producer-evidence.v0.json"), Path.Combine(richA, "sidecars", "ownership.v0.json"), Path.Combine(richA, "sidecars", "delta.json"), null, null, listFile);
            if (rcA2 != 0) throw new Exception($"re-ingest exited {rcA2}");
            var archSidecar = File.ReadAllText(Path.Combine(archTmp, "input", "archived.v0.json"));
            if (!archSidecar.Contains("\"svc\"")) throw new Exception("plain list not wrapped into archived.v0.json");
            var planA = LoadEngine(archTmp).BuildPlan();
            if (planA.Waves.Any(w => w.ReleaseUnits.Any(u => u.Repo == "svc"))) throw new Exception("archived repo must not appear in any wave");
            var svcA = planA.Repos.FirstOrDefault(r => r.Repo == "svc") ?? throw new Exception("svc missing from plan rows");
            if (svcA.Classification != "affected") throw new Exception($"classification changed to {svcA.Classification} — archived must NOT change it");
            if (svcA.ActionType != "archived-excluded") throw new Exception($"action {svcA.ActionType}");
            if (!svcA.Reasons.Any(r => r.Contains("ARCHIVED"))) throw new Exception("named ARCHIVED reason missing");
            if (!Report.Render(planA).Contains("archived-excluded")) throw new Exception("report must show the archived-excluded action");
            Console.WriteLine("ok   plan-archived-exclusion (evidence kept, waves excluded, named reason; plain-list carrier wraps)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL plan-archived-exclusion: {ex.Message}"); }
        finally { if (Directory.Exists(archTmp)) Directory.Delete(archTmp, true); }

        // PR #18 review r6: (a) a QUALIFIED archived key absent from the fixture never falls back to its
        // leaf (host/org-a/svc must not archive the fixture's svc); (b) an invalid --archived sidecar is
        // refused BEFORE the swap — the existing usable fixture survives untouched and still loads.
        var archQTmp = Path.Combine(Path.GetTempPath(), "ua-archq-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var richQ = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var svcQ = new[] { Path.Combine(richQ, "scans", "svc") };
            string pQ = Path.Combine(richQ, "sidecars", "producer-evidence.v0.json"), oQ = Path.Combine(richQ, "sidecars", "ownership.v0.json"), dQ = Path.Combine(richQ, "sidecars", "delta.json");
            var sideQ = Path.Combine(archQTmp, "sidecars"); Directory.CreateDirectory(sideQ);
            var fixQ = Path.Combine(archQTmp, "fixture");

            var qualified = Path.Combine(sideQ, "qualified.json");
            File.WriteAllText(qualified, "{\"schemaVersion\":\"archived.v0\",\"repos\":[\"example.invalid/org-a/svc\"]}\n");
            if (Ingest.Run(svcQ, fixQ, pQ, oQ, dQ, null, null, qualified) != 0) throw new Exception("ingest with a qualified archived key failed");
            var planQ = LoadEngine(fixQ).BuildPlan();
            var svcRow = planQ.Repos.FirstOrDefault(r => r.Repo == "svc") ?? throw new Exception("svc missing from plan rows");
            if (svcRow.ActionType == "archived-excluded") throw new Exception("qualified key example.invalid/org-a/svc archived the unrelated fixture repo svc via leaf fallback");
            if (!planQ.Waves.Any(w => w.ReleaseUnits.Any(u => u.Repo == "svc"))) throw new Exception("svc lost its wave work to a non-matching qualified archived key");

            var before = File.ReadAllText(Path.Combine(fixQ, "input", "archived.v0.json"));
            foreach (var (name, body, rc) in new[] { ("v1.json", "{\"schemaVersion\":\"archived.v1\",\"repos\":[]}", 5), ("bad.json", "{\"schemaVersion\":\"archived.v0\",\"repos\":[", 5), ("null-repos.json", "{\"schemaVersion\":\"archived.v0\",\"repos\":null}", 5) })
            {
                var badPath = Path.Combine(sideQ, name);
                File.WriteAllText(badPath, body);
                var got = Ingest.Run(svcQ, fixQ, pQ, oQ, dQ, null, null, badPath);
                if (got != rc) throw new Exception($"{name}: ingest exited {got}, expected {rc}");
            }
            var missingRc = Ingest.Run(svcQ, fixQ, pQ, oQ, dQ, null, null, Path.Combine(sideQ, "does-not-exist.json"));
            if (missingRc != 3) throw new Exception($"missing --archived: ingest exited {missingRc}, expected 3");
            if (File.ReadAllText(Path.Combine(fixQ, "input", "archived.v0.json")) != before) throw new Exception("a refused --archived replaced the existing fixture");
            LoadEngine(fixQ).BuildPlan(); // the surviving fixture must still load
            if (Directory.GetDirectories(archQTmp, ".fixture.*").Length != 0) throw new Exception("a refused --archived left swap siblings behind");
            Console.WriteLine("ok   ingest-archived-validated-qualified-exact (no leaf fallback for qualified keys; invalid sidecar refused pre-swap, fixture intact)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-archived-validated-qualified-exact: {ex.Message}"); }
        finally { if (Directory.Exists(archQTmp)) Directory.Delete(archQTmp, true); }

        // SPEC-008 §7.4: two-repo estate end-to-end on committed real scans — machine-checked forever
        var estateTmp = Path.Combine(Path.GetTempPath(), "ua-estate2-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var rich2 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var side2 = Path.Combine(rich2, "sidecars-estate2");
            var rc2 = Ingest.Run(new[] { Path.Combine(rich2, "scans", "billing"), Path.Combine(rich2, "scans", "shipping") }, estateTmp,
                Path.Combine(side2, "producer-evidence.v0.json"), Path.Combine(side2, "ownership.v0.json"), Path.Combine(side2, "delta.json"));
            if (rc2 != 0) throw new Exception($"ingest exited {rc2} (exit 2 must be retired)");
            var plan2 = LoadEngine(estateTmp).BuildPlan();
            var affected2 = plan2.Repos.Where(r => r.Classification == "affected").Select(r => r.Repo).ToList();
            if (!affected2.Contains("billing") || !affected2.Contains("shipping")) throw new Exception($"affected repos: {string.Join(",", affected2)}");
            if (plan2.Repos.Any(r => r.Classification == "affected" && !r.EvidenceKinds.Contains("lockfile-rows.v2"))) throw new Exception("missing lockfile-rows.v2 provenance");
            if (plan2.Waves.Count != 1 || plan2.Waves[0].ReleaseUnits.Count != 2) throw new Exception($"waves: {plan2.Waves.Count}, units: {plan2.Waves.FirstOrDefault()?.ReleaseUnits.Count}");
            if (plan2.Uncertainty.Findings is { Count: > 0 }) throw new Exception("cross-repo version difference must not be a finding");
            var report2 = Report.Render(plan2);
            if (report2.Contains("### Findings")) throw new Exception("no Findings section expected");
            Console.WriteLine("ok   ingest-estate2-e2e (two-repo real scans, v2 provenance, one wave two units, zero findings)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-estate2-e2e: {ex.Message}"); }
        finally { if (Directory.Exists(estateTmp)) Directory.Delete(estateTmp, true); }

        // SPEC-008 §7.4a: mixed lockfile/no-lockfile run — lockfile-less repo contributes no repos[] entry
        try
        {
            var rich3 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var side3 = Path.Combine(rich3, "sidecars-estate2");
            var mixedTmp = Path.Combine(Path.GetTempPath(), "ua-mixed-" + Guid.NewGuid().ToString("N")[..8]);
            var rc3 = Ingest.Run(new[] { Path.Combine(rich3, "scans", "billing"), Path.Combine(rich3, "scans", "shipping"), Path.Combine(rich3, "scans", "cleanrepo") }, mixedTmp,
                Path.Combine(side3, "producer-evidence.v0.json"), Path.Combine(side3, "ownership.v0.json"), Path.Combine(side3, "delta.json"));
            if (rc3 != 0) throw new Exception($"ingest exited {rc3}");
            var v2path = Path.Combine(mixedTmp, "input", "lockfile-rows.v2.json");
            if (!File.Exists(v2path)) throw new Exception("lockfile-rows.v2.json missing");
            var v2doc = JsonDocument.Parse(File.ReadAllText(v2path)).RootElement;
            var reposN = v2doc.GetProperty("repos").GetArrayLength();
            if (reposN != 2) throw new Exception($"repos[] has {reposN} entries, expected exactly 2 (cleanrepo contributes none)");
            Console.WriteLine("ok   ingest-mixed-run (lockfile-less repo adds no repos[] entry)"); pass++;
            Directory.Delete(mixedTmp, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-mixed-run: {ex.Message}"); }

        // SPEC-008 §7.5: v2 duplicate repos[] entry -> typed rejection
        try
        {
            var anyF = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "golden", "plan.json")));
            var s4 = Path.Combine(Path.GetTempPath(), "ua-v2dup-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(s4, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(anyF, "input"))) File.Copy(f, Path.Combine(s4, "input", Path.GetFileName(f)));
            foreach (var stale in new[] { "lockfile-rows.v0.json", "lockfile-rows.v1.json" }) File.Delete(Path.Combine(s4, "input", stale));
            File.WriteAllText(Path.Combine(s4, "input", "lockfile-rows.v2.json"),
                "{\"schemaVersion\":\"lockfile-rows.v2\",\"repos\":[{\"repo\":\"R-dup\",\"rows\":[{\"packageId\":\"P\",\"type\":\"direct\",\"version\":\"1.0.0\",\"lockfile\":\"a\",\"tfm\":\"net8.0\"}]},{\"repo\":\"R-dup\",\"rows\":[{\"packageId\":\"Q\",\"type\":\"direct\",\"version\":\"1.0.0\",\"lockfile\":\"a\",\"tfm\":\"net8.0\"}]}]}");
            try { LoadEngine(s4).BuildPlan(); fail++; Console.WriteLine("FAIL v2-duplicate-repo-rejection (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("duplicate repos[] entry"))
            { Console.WriteLine("ok   v2-duplicate-repo-rejection"); pass++; }
            Directory.Delete(s4, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL v2-duplicate-repo-rejection: {ex.Message}"); }

        // SPEC-008 §7.5: v1 + v2 files both present -> typed rejection
        try
        {
            var withL = Directory.GetDirectories(fixturesRoot).First(d => File.Exists(Path.Combine(d, "input", "lockfile-rows.v1.json")));
            var s5 = Path.Combine(Path.GetTempPath(), "ua-bothfiles-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(s5, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(withL, "input"))) File.Copy(f, Path.Combine(s5, "input", Path.GetFileName(f)));
            File.Copy(Path.Combine(s5, "input", "lockfile-rows.v1.json"), Path.Combine(s5, "input", "lockfile-rows.v2.json"));
            try { LoadEngine(s5).BuildPlan(); fail++; Console.WriteLine("FAIL both-lockfile-files-rejection (no exception)"); }
            catch (UaException ex) when (ex.Message.Contains("multiple lockfile inputs"))
            { Console.WriteLine("ok   both-lockfile-files-rejection"); pass++; }
            Directory.Delete(s5, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL both-lockfile-files-rejection: {ex.Message}"); }

        // SPEC-009 acceptance: ua apply — manifest golden, verified patch, refusals, policies, gates
        try
        {
            var f13 = Path.Combine(fixturesRoot, "F13-apply-cpm-override");
            var out13 = Path.Combine(Path.GetTempPath(), "ua-apply13-" + Guid.NewGuid().ToString("N")[..8]);
            var svc13 = Path.Combine(Path.GetTempPath(), "ua-apply13-repo-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "svc"), svc13);
            BindSnapshot(svc13, f13, "svc");
            var rcA = Apply.Run(f13, svc13, out13);
            if (rcA != 0) throw new Exception($"apply exited {rcA}");
            var manifestGolden = File.ReadAllText(Path.Combine(f13, "golden", "apply.v1.json"));
            var manifestActual = File.ReadAllText(Path.Combine(out13, "apply.v1.json"));
            if (manifestActual != manifestGolden) throw new Exception("apply.v1 manifest differs from golden");
            var patchGolden = File.ReadAllText(Path.Combine(f13, "golden", "patches", "wave-1.patch"));
            var patchActual = File.ReadAllText(Path.Combine(out13, "wave-1.patch"));
            if (patchActual != patchGolden) throw new Exception("wave-1.patch differs from golden");
            if (!patchActual.Contains("Version=\"1.1.0\"") || !patchActual.Contains("VersionOverride=\"1.1.0\"")) throw new Exception("patch misses an expected edit");
            Console.WriteLine("ok   apply-F13 (manifest + verified patch goldens)"); pass++;
            Directory.Delete(out13, true); Directory.Delete(svc13, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-F13: {ex.Message}"); }

        // already-satisfied: pin at 2.0.0 under a 1.0.0→1.1.0 delta ⇒ N4, empty patch, never a downgrade
        try
        {
            var f13b = Path.Combine(fixturesRoot, "F13-apply-cpm-override");
            var scratch = Path.Combine(Path.GetTempPath(), "ua-ahead-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(scratch, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(f13b, "input"))) File.Copy(f, Path.Combine(scratch, "input", Path.GetFileName(f)));
            var pePath = Path.Combine(scratch, "input", "package-evidence.v0.json");
            File.WriteAllText(pePath, File.ReadAllText(pePath).Replace("\"1.0.0\"", "\"2.0.0\"").Replace("\"0.9.0\"", "\"2.0.0\""));
            var repoCopy = Path.Combine(Path.GetTempPath(), "ua-ahead-repo-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "svc"), repoCopy);
            File.WriteAllText(Path.Combine(repoCopy, "Directory.Packages.props"),
                File.ReadAllText(Path.Combine(repoCopy, "Directory.Packages.props")).Replace("Version=\"1.0.0\"", "Version=\"2.0.0\""));
            File.WriteAllText(Path.Combine(repoCopy, "src", "Worker", "Worker.csproj"),
                File.ReadAllText(Path.Combine(repoCopy, "src", "Worker", "Worker.csproj")).Replace("VersionOverride=\"0.9.0\"", "VersionOverride=\"2.0.0\""));
            var outA = Path.Combine(Path.GetTempPath(), "ua-ahead-out-" + Guid.NewGuid().ToString("N")[..8]);
            BindSnapshot(repoCopy, scratch, "svc");
            var rcB = Apply.Run(scratch, repoCopy, outA);
            var mText = File.ReadAllText(Path.Combine(outA, "apply.v1.json"));
            if (rcB != 0) throw new Exception($"exited {rcB}");
            if (!mText.Contains("already at or above")) throw new Exception("missing N4 already-satisfied note");
            if (mText.Contains("\"kind\": \"E2\"")) throw new Exception("E2 edit emitted for an already-satisfied pin (downgrade)");
            var patchPath = Path.Combine(outA, "wave-1.patch");
            if (!File.Exists(patchPath) || File.ReadAllText(patchPath) != "") throw new Exception("expected an EMPTY wave-1.patch");
            Console.WriteLine("ok   apply-already-satisfied (N4, empty patch, no downgrade)"); pass++;
            Directory.Delete(scratch, true); Directory.Delete(repoCopy, true); Directory.Delete(outA, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-already-satisfied: {ex.Message}"); }

        // stale-evidence refusal: checkout pin drifted to 9.9.9 ⇒ exit 6
        try
        {
            var f13c = Path.Combine(fixturesRoot, "F13-apply-cpm-override");
            var repoCopy2 = Path.Combine(Path.GetTempPath(), "ua-stale-repo-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "svc"), repoCopy2);
            File.WriteAllText(Path.Combine(repoCopy2, "Directory.Packages.props"),
                File.ReadAllText(Path.Combine(repoCopy2, "Directory.Packages.props")).Replace("Version=\"1.0.0\"", "Version=\"9.9.9\""));
            var outS = Path.Combine(Path.GetTempPath(), "ua-stale-out-" + Guid.NewGuid().ToString("N")[..8]);
            BindSnapshot(repoCopy2, f13c, "svc"); // the tree claims the evidence's revision while its pin says otherwise: stale evidence
            var rcC = Apply.Run(f13c, repoCopy2, outS);
            if (rcC != 6) throw new Exception($"exited {rcC}, expected 6");
            Console.WriteLine("ok   apply-stale-refusal (exit 6)"); pass++;
            if (Directory.Exists(repoCopy2)) Directory.Delete(repoCopy2, true); if (Directory.Exists(outS)) Directory.Delete(outS, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-stale-refusal: {ex.Message}"); }

        // ambiguous-site refusal: two identical pins in the window ⇒ exit 6
        try
        {
            var f13d = Path.Combine(fixturesRoot, "F13-apply-cpm-override");
            var repoCopy3 = Path.Combine(Path.GetTempPath(), "ua-amb-repo-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "svc"), repoCopy3);
            File.WriteAllText(Path.Combine(repoCopy3, "Directory.Packages.props"),
                "<Project>\n<ItemGroup><PackageVersion Include=\"Contoso.Core\" Version=\"1.0.0\" /><PackageVersion Include=\"Contoso.Core\" Version=\"1.0.0\" /></ItemGroup></Project>\n");
            var outM = Path.Combine(Path.GetTempPath(), "ua-amb-out-" + Guid.NewGuid().ToString("N")[..8]);
            BindSnapshot(repoCopy3, f13d, "svc");
            var rcD = Apply.Run(f13d, repoCopy3, outM);
            if (rcD != 6) throw new Exception($"exited {rcD}, expected 6");
            Console.WriteLine("ok   apply-ambiguous-refusal (exit 6)"); pass++;
            if (Directory.Exists(repoCopy3)) Directory.Delete(repoCopy3, true); if (Directory.Exists(outM)) Directory.Delete(outM, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-ambiguous-refusal: {ex.Message}"); }

        // transitive honesty: the Newtonsoft.Json delta on svc ⇒ all no-edit-site (N1)
        try
        {
            var tmpNJ = Path.Combine(Path.GetTempPath(), "ua-nj-" + Guid.NewGuid().ToString("N")[..8]);
            var rcE = Ingest.Run(new[] { Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "scans", "svc")) }, tmpNJ,
                Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sidecars", "producer-evidence.v0.json")),
                Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sidecars", "ownership.v0.json")),
                Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sidecars", "delta.json")));
            if (rcE != 0) throw new Exception($"ingest exited {rcE}");
            var outNJ = Path.Combine(Path.GetTempPath(), "ua-nj-out-" + Guid.NewGuid().ToString("N")[..8]);
            var rcF = Apply.Run(tmpNJ, null, outNJ);
            if (rcF != 0) throw new Exception($"apply exited {rcF}");
            var t = File.ReadAllText(Path.Combine(outNJ, "apply.v1.json"));
            if (!t.Contains("\"action\": \"no-edit-site\"") || !t.Contains("no evidenced direct edit site")) throw new Exception("expected N1 no-edit-site");
            if (t.Contains("\"kind\": \"E")) throw new Exception("transitive exposure must not produce edits");
            Console.WriteLine("ok   apply-transitive-honesty (all no-edit-site, N1)"); pass++;
            Directory.Delete(tmpNJ, true); Directory.Delete(outNJ, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-transitive-honesty: {ex.Message}"); }

        // gated waves: conditional (F2) and provisional (F3b) gates carried verbatim
        try
        {
            foreach (var (name, wantCond, wantBlocked) in new[] { ("F2-outside-team-producer", true, false), ("F3b-conflicting-producers", false, true) })
            {
                var dir = Path.Combine(fixturesRoot, name);
                var outG = Path.Combine(Path.GetTempPath(), "ua-gate-" + Guid.NewGuid().ToString("N")[..8]);
                var rcG = Apply.Run(dir, null, outG);
                if (rcG != 0) throw new Exception($"{name}: apply exited {rcG}");
                var t = File.ReadAllText(Path.Combine(outG, "apply.v1.json"));
                if (wantCond && !t.Contains("\"condition\"")) throw new Exception($"{name}: condition not carried");
                if (wantBlocked && !t.Contains("\"blockedOn\"")) throw new Exception($"{name}: blockedOn not carried");
                Directory.Delete(outG, true);
            }
            Console.WriteLine("ok   apply-gated-waves (condition + blockedOn verbatim)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL apply-gated-waves: {ex.Message}"); }

        // SPEC-010 acceptance: ua push — dry-run golden, local execution, gated commits, refusals, rollback
        string ScratchRepo(string name, string fixture = "F13-apply-cpm-override")
        {
            var dir = Path.Combine(Path.GetTempPath(), "ua-push-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "svc"), dir);
            Push.Git(dir, "init -q .", out _, out _);
            Push.Git(dir, "config user.email ua@test", out _, out _);
            Push.Git(dir, "config user.name ua-selftest", out _, out _);
            Push.Git(dir, "add -A", out _, out _);
            Push.Git(dir, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(dir, "branch -m main", out _, out _);
            return dir;
        }
        // A fixture whose evidence states the commit a checkout is at — what binding requires
        // (docs/contracts/ua-dependency-graph-v0.md §24): a copy of `fixtureDir` whose package rows carry
        // `repoDir`'s HEAD, with the checkout's origin naming their repository. Committed fixtures state a
        // revision no checkout can be at. `rename`: the evidence's name for the repository, when the
        // checkout's origin names it differently (every input file; exact string values only).
        string Stating(string fixtureDir, string repoDir, (string From, string To)? rename = null)
        {
            Push.Git(repoDir, "rev-parse HEAD", out var head, out _);
            var dir = Path.Combine(Path.GetTempPath(), "ua-stating-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fixtureDir, dir);
            var input = Path.Combine(dir, "input");
            foreach (var file in Directory.GetFiles(input).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file));
                if (node is null) continue;
                void Walk(System.Text.Json.Nodes.JsonNode? n)
                {
                    switch (n)
                    {
                        case System.Text.Json.Nodes.JsonObject o:
                            foreach (var key in o.Select(kv => kv.Key).ToList())
                            {
                                if (rename is { } r && o[key] is System.Text.Json.Nodes.JsonValue val && val.TryGetValue<string>(out var text0) && text0 == r.From) o[key] = r.To;
                                else Walk(o[key]);
                            }
                            break;
                        case System.Text.Json.Nodes.JsonArray a: foreach (var x in a) Walk(x); break;
                    }
                }
                Walk(node);
                if (Path.GetFileName(file) == "package-evidence.v0.json" && node["facts"] is System.Text.Json.Nodes.JsonArray facts)
                    foreach (var f in facts) f!["commitSha"] = head.Trim();
                File.WriteAllText(file, node.ToJsonString());
            }
            Push.Git(repoDir, "remote get-url origin", out var origin0, out _);
            if (origin0.Trim().Length == 0)
            {
                var repos = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(input, "package-evidence.v0.json")))!["facts"]!.AsArray().Select(f => f!["repo"]!.GetValue<string>()).Distinct().ToList();
                var name = repos.Count == 1 ? repos[0] : Path.GetFileName(repoDir);
                Push.Git(repoDir, $"remote add origin \"{Path.Combine(Path.GetTempPath(), "ua-origin-" + Guid.NewGuid().ToString("N")[..8], name)}\"", out _, out _);
            }
            return dir;
        }
        try
        {
            // dry-run golden (fixture-only, no git, no checkout)
            var dryOut = Path.Combine(Path.GetTempPath(), "ua-pd-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, dryOut, true, false) != 0) throw new Exception("dry-run exited nonzero");
            if (File.ReadAllText(Path.Combine(dryOut, "push.v1.json")) != File.ReadAllText(Path.Combine(fixturesRoot, "F13-apply-cpm-override", "golden", "push", "dry-run.v1.json")))
                throw new Exception("dry-run report differs from golden");
            Console.WriteLine("ok   push-dryrun-golden (fixture-only)"); pass++;
            Directory.Delete(dryOut, true);

            // local execution: branch + gated commit + clean tree + waves[] golden + observed sha
            var repo1 = ScratchRepo("local");
            var fx1 = Stating(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo1); // the evidence states the commit the clone is at
            var out1 = Path.Combine(Path.GetTempPath(), "ua-pl-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(fx1, repo1, "main", out1, false, false) != 0) throw new Exception("local push exited nonzero");
            Push.Git(repo1, "rev-parse --verify ua/wave-1/Contoso.Core-1.0.0-to-1.1.0", out var sha1, out _);
            if (sha1.Trim().Length != 40) throw new Exception("branch missing");
            Push.Git(repo1, "log --format=%s -1 ua/wave-1/Contoso.Core-1.0.0-to-1.1.0", out var subj1, out _);
            if (subj1.Trim() != "ua: Contoso.Core 1.0.0 -> 1.1.0 (wave 1)") throw new Exception($"commit subject: {subj1.Trim()}");
            Push.Git(repo1, "log --format=%b -1 ua/wave-1/Contoso.Core-1.0.0-to-1.1.0", out var body1, out _);
            if (!body1.Contains("wave-status: ready") || !body1.Contains("prerequisite: Contoso.Core 1.1.0 available")) throw new Exception("commit body missing gates/prereqs");
            Push.Git(repo1, "status --porcelain", out var st1, out _);
            if (st1.Trim().Length > 0) throw new Exception("working tree dirty after push");
            Push.Git(repo1, "rev-parse --abbrev-ref HEAD", out var head1, out _);
            if (head1.Trim() != "main") throw new Exception($"user branch changed: {head1.Trim()}");
            var rep1 = File.ReadAllText(Path.Combine(out1, "push.v1.json"));
            if (!rep1.Contains(sha1.Trim()[..10])) throw new Exception("observed sha missing from report");
            Console.WriteLine("ok   push-local-F13 (branch+commit+gates, clean tree, sha observed)"); pass++;
            // idempotency-by-refusal: re-run refuses, mutates nothing
            Push.Git(repo1, "for-each-ref", out var refsBefore, out _);
            if (Push.Run(fx1, repo1, "main", out1, false, false) != 7) throw new Exception("re-run must refuse exit 7");
            Push.Git(repo1, "for-each-ref", out var refsAfter, out _);
            if (refsBefore != refsAfter) throw new Exception("refusing re-run mutated refs");
            Console.WriteLine("ok   push-idempotency (re-run refuses, nothing force-updated)"); pass++;
            ForceDelete(repo1); if (Directory.Exists(out1)) Directory.Delete(out1, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL push-F13-battery: {ex.Message}"); }

        try
        {
            // gated commits (SPEC-010 acceptance 3a): conditional (F14) and provisional (F15) commit bodies carry P3b/P3c
            string GateScratch(string fixture)
            {
                var dir = Path.Combine(Path.GetTempPath(), "ua-gate-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(Path.Combine(dir, "src"));
                File.WriteAllText(Path.Combine(dir, "src", "App.csproj"),
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup><PackageReference Include=\"Bogus.Pin\" Version=\"1.0.0\" /></ItemGroup>\n</Project>\n");
                Push.Git(dir, "init -q .", out _, out _);
            Push.Git(dir, "config user.email ua@test", out _, out _);
            Push.Git(dir, "config user.name ua-selftest", out _, out _);
                Push.Git(dir, "add -A", out _, out _);
                Push.Git(dir, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
                Push.Git(dir, "branch -m main", out _, out _);
                return dir;
            }
            foreach (var (name, want) in new[] {
                ("F14-gated-apply-conditional", new[] { "wave-status: conditional", "condition: external team-b releases Bogus.Pin >= 2.0.0" }),
                ("F15-gated-apply-provisional", new[] { "wave-status: provisional", "blocked-on: C1" }),
            })
            {
                var repo = GateScratch(name);
                var og = Path.Combine(Path.GetTempPath(), "ua-pg-" + Guid.NewGuid().ToString("N")[..8]);
                if (Push.Run(Stating(Path.Combine(fixturesRoot, name), repo), repo, "main", og, false, false) != 0) throw new Exception($"{name}: push exited nonzero");
                Push.Git(repo, "log --format=%b -1 ua/wave-2/Bogus.Pin-1.0.0-to-2.0.0", out var body, out _);
                foreach (var line in want)
                    if (!body.Contains(line)) throw new Exception($"{name}: commit body missing '{line}'");
                ForceDelete(repo); if (Directory.Exists(og)) Directory.Delete(og, true);
            }
            Console.WriteLine("ok   push-gated-commits (conditional + provisional bodies)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL push-gated-commits: {ex.Message}"); }

        try
        {
            // refusals: dirty tree, missing base, --pr without token, rollback on hook failure, base drift
            var repo2 = ScratchRepo("dirty");
            File.WriteAllText(Path.Combine(repo2, "uncommitted.txt"), "x");
            var o2 = Path.Combine(Path.GetTempPath(), "ua-pr2-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo2, "main", o2, false, false) != 7) throw new Exception("dirty tree must refuse");
            Console.WriteLine("ok   push-refusal-dirty-tree"); pass++;
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo2, "nope", o2, false, false) != 7) throw new Exception("missing base must refuse");
            Console.WriteLine("ok   push-refusal-missing-base"); pass++;
            var savedToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", null);
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo2, "main", o2, false, true) != 7) throw new Exception("--pr without GITHUB_TOKEN must refuse");
            if (savedToken is not null) Environment.SetEnvironmentVariable("GITHUB_TOKEN", savedToken);
            Console.WriteLine("ok   push-refusal-pr-without-token"); pass++;
            File.Delete(Path.Combine(repo2, "uncommitted.txt"));
            ForceDelete(repo2); if (Directory.Exists(o2)) Directory.Delete(o2, true);

            // rollback: failing pre-commit hook -> refusal AND the branch never survives (SPEC-010 §3.3b)
            var repo3 = ScratchRepo("hook");
            var hookPath = Path.Combine(repo3, ".git", "hooks", "pre-commit");
            File.WriteAllText(hookPath, "#!/bin/sh\nexit 1\n");
            if (OperatingSystem.IsWindows())
                { /* Git for Windows runs hooks via its bundled sh without the exec bit */ }
                else File.SetUnixFileMode(hookPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var o3 = Path.Combine(Path.GetTempPath(), "ua-pr3-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(Stating(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo3), repo3, "main", o3, false, false) != 7) throw new Exception("hook failure must refuse exit 7");
            Push.Git(repo3, "rev-parse --verify ua/wave-1/Contoso.Core-1.0.0-to-1.1.0", out var gone, out _);
            if (gone.Trim().Length > 0) throw new Exception("branch survived a failed commit — rollback broken");
            Console.WriteLine("ok   push-rollback-on-hook-failure (branch absent)"); pass++;
            ForceDelete(repo3); if (Directory.Exists(o3)) Directory.Delete(o3, true);

            // base drift: the base branch's tree no longer carries the version the evidence states -> the site
            // verifier refuses, even though the tree is bound and the working tree is clean
            var repo4 = ScratchRepo("drift");
            File.WriteAllText(Path.Combine(repo4, "Directory.Packages.props"),
                File.ReadAllText(Path.Combine(repo4, "Directory.Packages.props")).Replace("Version=\"1.0.0\"", "Version=\"9.9.9\""));
            Push.Git(repo4, "add -A", out _, out _);
            Push.Git(repo4, "-c user.email=ua@test -c user.name=ua commit -qm drift", out _, out _);
            var o4 = Path.Combine(Path.GetTempPath(), "ua-pr4-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(Stating(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), repo4), repo4, "main", o4, false, false) != 6) throw new Exception("base drift must refuse via apply verification (exit 6)");
            Console.WriteLine("ok   push-refusal-base-drift (verification targets the base tree)"); pass++;
            ForceDelete(repo4); if (Directory.Exists(o4)) Directory.Delete(o4, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL push-refusals: {ex.Message}"); }

        // SPEC-011: --scans-root — equality, determinism, broken child, missing root, union, sidecar explicitness
        try
        {
            var rich = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var scansRoot = Path.Combine(rich, "scans");
            (string Name, string Text)[] OutputFiles(string dir) => Directory.GetFiles(Path.Combine(dir, "input")).OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToArray();

            var a = Path.Combine(Path.GetTempPath(), "ua-sr-a-" + Guid.NewGuid().ToString("N")[..8]);
            var b = Path.Combine(Path.GetTempPath(), "ua-sr-b-" + Guid.NewGuid().ToString("N")[..8]);
            var side = Path.Combine(rich, "sidecars-estate2");
            var sideP = new[] { Path.Combine(rich, "sidecars", "producer-evidence.v0.json"), Path.Combine(rich, "sidecars", "ownership.v0.json"), Path.Combine(rich, "sidecars", "delta.json") };
            if (Ingest.Run(Array.Empty<string>(), a, sideP[0], sideP[1], sideP[2], scansRoot) != 0) throw new Exception("scans-root run failed");
            var explicitDirs = new[] { "billing", "cleanrepo", "corelib", "legacy", "shipping", "svc" }.Select(n => Path.Combine(scansRoot, n)).ToArray(); // discovery order — svc-net48 EXCLUDED (alternate svc snapshot; deliberate combination requires explicit dirs)
            if (Ingest.Run(explicitDirs, b, sideP[0], sideP[1], sideP[2]) != 0) throw new Exception("explicit run failed");
            if (!OutputFiles(a).SequenceEqual(OutputFiles(b))) throw new Exception("scans-root output differs from explicit-dirs output");
            Console.WriteLine("ok   ingest-scans-root-equality (byte-identical to explicit dirs)"); pass++;

            var c = Path.Combine(Path.GetTempPath(), "ua-sr-c-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(Array.Empty<string>(), c, sideP[0], sideP[1], sideP[2], scansRoot) != 0) throw new Exception("second run failed");
            if (!OutputFiles(a).SequenceEqual(OutputFiles(c))) throw new Exception("two scans-root runs differ");
            Console.WriteLine("ok   ingest-scans-root-determinism"); pass++;

            var u = Path.Combine(Path.GetTempPath(), "ua-sr-u-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { Path.Combine(scansRoot, "svc") }, u, sideP[0], sideP[1], sideP[2], scansRoot) != 0) throw new Exception("union run failed");
            var ub = Path.Combine(Path.GetTempPath(), "ua-sr-ub-" + Guid.NewGuid().ToString("N")[..8]);
            // reference: explicit-first order (svc, then discovery name order) — the union's effective order
            var unionOrder = new[] { "svc", "billing", "cleanrepo", "corelib", "legacy", "shipping" }.Select(n => Path.Combine(scansRoot, n)).ToArray();
            if (Ingest.Run(unionOrder, ub, sideP[0], sideP[1], sideP[2]) != 0) throw new Exception("union reference run failed");
            if (!OutputFiles(ub).SequenceEqual(OutputFiles(u))) throw new Exception("union output differs (explicit dir double-counted or dropped)");
            Console.WriteLine("ok   ingest-scans-root-union (explicit + discovered)"); pass++;
            foreach (var d in new[] { a, b, c, u, ub }) Directory.Delete(d, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-scans-root: {ex.Message}"); }

        try
        {
            var rich2 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            // broken child: manifest without facts warns and is skipped; good child still ingests
            var root1 = Path.Combine(Path.GetTempPath(), "ua-sr-root-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(root1, "broken")); Directory.CreateDirectory(Path.Combine(root1, "good"));
            File.WriteAllText(Path.Combine(root1, "broken", "scan-manifest.json"), "{}");
            File.Copy(Path.Combine(rich2, "scans", "cleanrepo", "facts.ndjson"), Path.Combine(root1, "good", "facts.ndjson"));
            File.Copy(Path.Combine(rich2, "scans", "cleanrepo", "scan-manifest.json"), Path.Combine(root1, "good", "scan-manifest.json"));
            var o1 = Path.Combine(Path.GetTempPath(), "ua-sr-o1-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(Array.Empty<string>(), o1, null, null, Path.Combine(rich2, "sidecars-estate2", "delta.json"), root1) != 0) throw new Exception("broken-child run failed");
            if (!File.Exists(Path.Combine(o1, "input", "package-evidence.v0.json"))) throw new Exception("good child not ingested");
            Console.WriteLine("ok   ingest-scans-root-broken-child (warn + skip, good child ingests)"); pass++;
            Directory.Delete(root1, true); Directory.Delete(o1, true);

            if (Ingest.Run(Array.Empty<string>(), Path.Combine(Path.GetTempPath(), "ua-x"), null, null, null, Path.Combine(Path.GetTempPath(), "ua-nope-" + Guid.NewGuid().ToString("N"))[0..^1] + "-absent") != 1)
                throw new Exception("missing root must exit 1");
            Console.WriteLine("ok   ingest-scans-root-missing-root (exit 1)"); pass++;

            // sidecar explicitness: two dirs, sidecar PRESENT in one dir but flag omitted => typed error (per kind).
            // DELTA is exempt since the estate-first flow: omitting --delta proceeds delta-less, and a delta.json
            // sitting in a scan dir is still NEVER auto-discovered for multi-dir runs
            var d1 = Path.Combine(rich2, "scans", "svc"); var d2 = Path.Combine(rich2, "scans", "billing");
            var o2 = Path.Combine(Path.GetTempPath(), "ua-sr-o2-" + Guid.NewGuid().ToString("N")[..8]);
            var eP = Path.Combine(rich2, "sidecars-estate2", "producer-evidence.v0.json");
            var eO = Path.Combine(rich2, "sidecars-estate2", "ownership.v0.json");
            var eD = Path.Combine(rich2, "sidecars-estate2", "delta.json");
            foreach (var omit in new[] { "producer", "ownership" })
            {
                var tmpScan = Path.Combine(Path.GetTempPath(), "ua-sr-scan-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(d1, tmpScan);
                // present-but-implicit: copy the omitted sidecar INTO a scan dir — old code would auto-find it
                var srcFile = omit switch { "producer" => eP, "ownership" => eO, _ => eD };
                File.Copy(srcFile, Path.Combine(tmpScan, Path.GetFileName(srcFile)), true);
                var rc = Ingest.Run(new[] { tmpScan, d2 }, o2,
                    omit == "producer" ? null : eP,
                    omit == "ownership" ? null : eO,
                    omit == "delta" ? null : eD);
                if (rc != 1) throw new Exception($"present-but-implicit {omit}: exit {rc}, expected 1");
                ForceDelete(tmpScan);
            }
            {
                var tmpScan = Path.Combine(Path.GetTempPath(), "ua-sr-scan-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(d1, tmpScan);
                File.Copy(eD, Path.Combine(tmpScan, "delta.json"), true); // present-but-implicit delta
                if (Ingest.Run(new[] { tmpScan, d2 }, o2, eP, eO, null) != 0) throw new Exception("omitted --delta must proceed (estate-first: delta optional)");
                if (File.Exists(Path.Combine(o2, "input", "delta.json"))) throw new Exception("a delta.json sitting in a scan dir must never be auto-discovered for multi-dir runs");
                ForceDelete(tmpScan);
            }
            Console.WriteLine("ok   ingest-scans-root-sidecar-explicitness (present-but-implicit refused, per kind; delta omitted = proceed, never auto-discovered)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-scans-root-cases: {ex.Message}"); }

        // SPEC-012 acceptance 2: from-version markers, trailer once per repo, rule-c gaps
        try
        {
            string PlanText(string f) => File.ReadAllText(Path.Combine(fixturesRoot, f, "golden", "plan.json"));
            var f9 = PlanText("F9-multi-lockfile-disagreement");
            if (!f9.Contains("12.0.3 in src/Worker/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("F9: Newtonsoft.Json 12.0.3 not marked");
            if (f9.Contains("0.9.0 in src/Worker/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("F9: Contoso.Core wrongly marked");
            var t = f9.Split("could not parse and contributed no rows", StringSplitOptions.None).Length - 1;
            if (t != 1) throw new Exception($"F9: trailer appears {t}x, expected exactly 1");
            if (!f9.Contains("svc coverage (lockfile-evidenced)")) throw new Exception("F9: rule-c gap missing");
            var f11 = PlanText("F11-mixed-relation");
            if (!f11.Contains("1.0.0 in src/LibA/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("F11: marker missing");
            if (!f11.Contains("R11 coverage (lockfile-evidenced)")) throw new Exception("F11: rule-c gap missing");
            var f12 = PlanText("F12-multi-repo-lockfiles");
            if (f12.Contains("coverage (lockfile-evidenced)")) throw new Exception("F12: billing/shipping are COMPLETE since SPEC-015 — no G2 gaps expected");
            if (!f12.Contains("scanNotes")) throw new Exception("F12: compile-health notes missing");
            if (f12.Contains("[delta from-version]")) throw new Exception("F12: cross-repo difference must not be marked");
            var f13 = PlanText("F13-apply-cpm-override");
            if (!f13.Contains("1.0.0 in src/Api/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("F13: marker missing");
            if (f13.Split("[delta from-version]").Length - 1 != 1) throw new Exception("F13: exactly one marker expected (delta package only)");
            var f10 = PlanText("F10-multi-lockfile-agreement");
            if (f10.Contains("[delta from-version]") || f10.Contains("lockfile-evidenced")) throw new Exception("F10: agreement fixture must be untouched");
            Console.WriteLine("ok   findings-ux (markers, trailer-once, rule-c gaps)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL findings-ux: {ex.Message}"); }

        // SPEC-013: --github-api override — real-path loopback stub, dry-run endpoint, refusals, env precedence, ssh origin
        try
        {
            // 1b: the override is exercised on the REAL HTTP path via an in-process loopback stub
            System.Net.HttpListener? listener = null;
            var port = 0;
            for (var bindAttempt = 0; bindAttempt < 8 && listener is null; bindAttempt++)
            {
                var candidate = new System.Net.HttpListener();
                candidate.Prefixes.Add($"http://127.0.0.1:{18080 + Random.Shared.Next(2000)}/");
                try { candidate.Start(); listener = candidate; port = int.Parse(candidate.Prefixes.First().Split(':')[2].TrimEnd('/')); } // prefix already carries the offset — parse, don't re-add
                catch (System.Net.HttpListenerException) { /* port busy — try another */ }
            }
            if (listener is null) throw new Exception("could not bind a loopback listener after 8 attempts");
            System.Threading.Tasks.Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync();
                var ok = ctx.Request.HttpMethod == "POST"
                    && ctx.Request.Url!.AbsolutePath == "/repos/joefeser/glm-stub/pulls" // owner/repo as the origin below names them
                    && (ctx.Request.Headers["Authorization"] ?? "").StartsWith("Bearer ");
                var resp = ctx.Response;
                if (!ok) { resp.StatusCode = 400; resp.Close(); return; } // a bad request must FAIL the test, never pass
                var payload = System.Text.Encoding.UTF8.GetBytes($"{{\"html_url\": \"http://127.0.0.1:{port}/stub-pr\"}}");
                resp.ContentType = "application/json";
                resp.OutputStream.Write(payload, 0, payload.Length);
                resp.Close();
            });
            var stubRepo = Path.Combine(Path.GetTempPath(), "ua-ghe-repo-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(stubRepo, "src"));
            File.WriteAllText(Path.Combine(stubRepo, "src", "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup><PackageReference Include=\"Bogus.Pin\" Version=\"1.0.0\" /></ItemGroup>\n</Project>\n");
            Push.Git(stubRepo, "init -q .", out _, out _);
            Push.Git(stubRepo, "config user.email ua@test", out _, out _);
            Push.Git(stubRepo, "config user.name ua", out _, out _);
            Push.Git(stubRepo, "add -A", out _, out _);
            Push.Git(stubRepo, "commit -qm base", out _, out _);
            Push.Git(stubRepo, "branch -m main", out _, out _);
            Push.Git(stubRepo, "remote add origin git@ghe.example.com:joefeser/glm-stub.git", out _, out _); // scp-style SSH origin (what validation parses)
            // the ghe host is unreachable offline — rewrite pushes to a local bare via insteadOf; validation
            // still reads the ghe-style origin URL, the actual push lands on the bare repo
            var bareRoot = Path.Combine(Path.GetTempPath(), "ua-ghe-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(bareRoot, "joefeser"));
            var bare = Path.Combine(bareRoot, "joefeser", "glm-stub.git");
            Push.Git(Path.GetTempPath(), $"clone --bare \"{stubRepo}\" \"{bare}\"", out _, out _);
            Push.Git(stubRepo, $"config url.\"{bareRoot}/\".insteadOf git@ghe.example.com:", out _, out _); // ghe:owner/repo -> <bareRoot>/owner/repo
            var gheOut = Path.Combine(Path.GetTempPath(), "ua-ghe-out-" + Guid.NewGuid().ToString("N")[..8]);
            var savedTok = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            var savedApi = Environment.GetEnvironmentVariable("GITHUB_API_URL");
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", "stub-token");
            Environment.SetEnvironmentVariable("GITHUB_API_URL", null);
            // binding: the evidence states the commit the repository is at, and names the repository its origin names
            var rcGhe = Push.Run(Stating(Path.Combine(fixturesRoot, "F14-gated-apply-conditional"), stubRepo, ("R1", "glm-stub")), stubRepo, "main", gheOut, false, true, $"http://127.0.0.1:{port}");
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", savedTok);
            if (savedApi is not null) Environment.SetEnvironmentVariable("GITHUB_API_URL", savedApi);
            var stubHit = File.ReadAllText(Path.Combine(gheOut, "push.v1.json")).Contains("stub-pr");
            listener.Stop();
            if (rcGhe != 0 || !stubHit) throw new Exception($"loopback stub run: exit {rcGhe}, prUrl recorded: {stubHit}");
            Console.WriteLine("ok   push-ghe-override (real HTTP path via loopback stub; scp-style origin parsed)"); pass++;
            ForceDelete(stubRepo); ForceDelete(bare); Directory.Delete(gheOut, true);

            // dry-run renders the overridden endpoint (no network)
            var dr = Path.Combine(Path.GetTempPath(), "ua-ghe-dry-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, dr, true, true, "https://ghe.example.com/api/v3/") != 0) throw new Exception("dry-run failed"); // --pr dry-run: endpoint visible, no token needed, no network
            var drText = File.ReadAllText(Path.Combine(dr, "push.v1.json"));
            if (!drText.Contains("POST https://ghe.example.com/api/v3/repos/<owner>/<repo>/pulls")) throw new Exception("dry-run endpoint not rendered (trailing slash trimmed?)");
            Console.WriteLine("ok   push-ghe-dryrun-endpoint"); pass++;
            Directory.Delete(dr, true);

            // refusals: non-loopback http; userinfo in base
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, Path.Combine(Path.GetTempPath(), "ua-x1"), true, true, "http://ghe.example.com/api/v3") != 7) throw new Exception("non-loopback http must refuse");
            if (Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, Path.Combine(Path.GetTempPath(), "ua-x2"), true, true, "https://user:pass@ghe.example.com/api/v3") != 7) throw new Exception("userinfo base must refuse");
            Console.WriteLine("ok   push-ghe-refusals (plaintext non-loopback; embedded credentials)"); pass++;

            // env precedence: GITHUB_API_URL honored, flag wins
            Environment.SetEnvironmentVariable("GITHUB_API_URL", "https://env.example.com/api/v3");
            var drEnv = Path.Combine(Path.GetTempPath(), "ua-ghe-env-" + Guid.NewGuid().ToString("N")[..8]);
            Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, drEnv, true, true, null);
            var envText = File.ReadAllText(Path.Combine(drEnv, "push.v1.json"));
            Environment.SetEnvironmentVariable("GITHUB_API_URL", savedApi);
            if (!envText.Contains("https://env.example.com/api/v3")) throw new Exception("GITHUB_API_URL not honored");
            var drFlag = Path.Combine(Path.GetTempPath(), "ua-ghe-flag-" + Guid.NewGuid().ToString("N")[..8]);
            Push.Run(Path.Combine(fixturesRoot, "F13-apply-cpm-override"), null, null, drFlag, true, true, "https://flag.example.com/api/v3");
            var flagText = File.ReadAllText(Path.Combine(drFlag, "push.v1.json"));
            if (!flagText.Contains("https://flag.example.com/api/v3") || flagText.Contains("env.example.com")) throw new Exception("flag must override env");
            Console.WriteLine("ok   push-ghe-env-precedence (env honored; flag wins)"); pass++;
            Directory.Delete(drEnv, true); Directory.Delete(drFlag, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL push-ghe: {ex.Message}"); }

        // net48 short-form evidence (real scan): rows parse, no unsupported gap, both from-version markers
        try
        {
            var richN = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var tmpN = Path.Combine(Path.GetTempPath(), "ua-n48-" + Guid.NewGuid().ToString("N")[..8]);
            var rcN = Ingest.Run(new[] { Path.Combine(richN, "scans", "svc-net48") }, tmpN,
                Path.Combine(richN, "sidecars", "producer-evidence.v0.json"),
                Path.Combine(richN, "sidecars", "ownership.v0.json"),
                Path.Combine(richN, "sidecars", "delta.json"));
            if (rcN != 0) throw new Exception($"ingest exited {rcN}");
            var lockDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(tmpN, "input", "lockfile-rows.v2.json"))).RootElement;
            var allRows = lockDoc.GetProperty("repos")[0].GetProperty("rows");
            if (allRows.GetArrayLength() != 7) throw new Exception($"expected 7 lockfile rows (net48 parses), got {allRows.GetArrayLength()}");
            // exact net48 resolutions — not just a row count
            var net48Rows = allRows.EnumerateArray()
                .Where(r => r.GetProperty("tfm").GetString() == "net48")
                .Select(r => (r.GetProperty("packageId").GetString(), r.GetProperty("version").GetString()))
                .OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
            var want = new[] { ("Contoso.Core", "0.9.0"), ("Newtonsoft.Json", "12.0.3") }.OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
            if (!net48Rows.SequenceEqual(want)) throw new Exception($"net48 rows wrong: {string.Join(",", net48Rows)}");
            var repN = Report.Render(LoadEngine(tmpN).BuildPlan());
            if (repN.Contains("could not parse and contributed no rows")) throw new Exception("T10a trailer present but nothing is unsupported");
            // exact marked resolutions — a wrongly-marked version fails, not just a wrong count
            if (!repN.Contains("12.0.3 in src/Worker/packages.lock.json (net48) [delta from-version]")) throw new Exception("net48 12.0.3 not marked");
            if (!repN.Contains("12.0.3 in src/Worker/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("net8.0 12.0.3 not marked");
            if (repN.Contains("13.0.1 in src/Api/packages.lock.json (net8.0) [delta from-version]")) throw new Exception("13.0.1 wrongly marked");
            if (repN.Contains("0.9.0 in src/Worker/packages.lock.json (net48) [delta from-version]")) throw new Exception("Contoso.Core 0.9.0 wrongly marked (not the delta package)");
            var totalMarks = repN.Split("[delta from-version]").Length - 1; // the COMPLETE marked set: exactly the two above, report-wide
            if (totalMarks != 2) throw new Exception($"expected exactly 2 markers report-wide, found {totalMarks}");
            Console.WriteLine("ok   net48-shortform-evidence (7 rows, no unsupported gap, markers on both TFMs)"); pass++;
            Directory.Delete(tmpN, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL net48-shortform-evidence: {ex.Message}"); }

        // SPEC-014: ua ownership — init golden, modes, update preserves/extends, feed-the-plan
        try
        {
            var richO = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var scansO = Path.Combine(richO, "scans");
            var goldenO = File.ReadAllText(Path.Combine(fixturesRoot, "ownership-init.golden.json"));
            var oi = Path.Combine(Path.GetTempPath(), "ua-own-i-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ownership.Init(Array.Empty<string>(), scansO, "team-a", "all-self", null, oi) != 0) throw new Exception("init failed");
            var produced = File.ReadAllText(oi);
            if (produced != goldenO) throw new Exception("init output differs from golden");
            if (!produced.Contains("\"repo\": \"svc\"") || produced.Contains("svc-net48")) throw new Exception("svc-net48 must collapse into svc");
            Console.WriteLine("ok   ownership-init-golden (all-self, ordinal, alternate collapsed)"); pass++;

            var ou = Path.Combine(Path.GetTempPath(), "ua-own-u-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ownership.Init(Array.Empty<string>(), scansO, "team-a", "unassigned", null, ou) != 0) throw new Exception("unassigned init failed");
            var docU = JsonDocument.Parse(File.ReadAllText(ou)).RootElement;
            if (docU.GetProperty("ownerships").GetArrayLength() != 0) throw new Exception("unassigned must emit zero ownerships");
            Console.WriteLine("ok   ownership-init-unassigned (empty ownerships, checklist to stderr)"); pass++;

            if (Ownership.Init(Array.Empty<string>(), scansO, "team-a", "team", "team-a", ou) == 0) throw new Exception("--team == --self must refuse");
            Console.WriteLine("ok   ownership-init-team-equals-self-refused"); pass++;

            // update: manual team preserved verbatim; new repo appended; absent kept + warned; mirrors preserved
            var existing = Path.Combine(Path.GetTempPath(), "ua-own-e-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(existing, JsonSerializer.Serialize(new
            {
                schemaVersion = "ownership.v0",
                selfTeamId = "team-a",
                ownerships = new[] { new { repo = "svc", team = "team-z" }, new { repo = "legacy", team = "team-a" } },
                mirrors = new[] { new { canonical = "legacy", aliases = new[] { "github.com/org/legacy-alias" } } },
            }, Json));
            var sub = Path.Combine(Path.GetTempPath(), "ua-own-s-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sub);
            foreach (var n in new[] { "svc", "billing" }) CopyDir(Path.Combine(scansO, n), Path.Combine(sub, n));
            var upd = Path.Combine(Path.GetTempPath(), "ua-own-upd-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ownership.Update(Array.Empty<string>(), sub, existing, "new-self", null, "", upd) != 0) throw new Exception("update failed");
            var updDoc = JsonDocument.Parse(File.ReadAllText(upd)).RootElement;
            var entries = updDoc.GetProperty("ownerships").EnumerateArray().ToDictionary(e => e.GetProperty("repo").GetString(), e => e.GetProperty("team").GetString());
            if (entries["svc"] != "team-z") throw new Exception("manual assignment not preserved verbatim");
            if (entries["billing"] != "team-a") throw new Exception("new repo not appended as self");
            if (entries["legacy"] != "team-a") throw new Exception("absent-but-assigned repo not kept");
            if (updDoc.GetProperty("mirrors").GetArrayLength() != 1) throw new Exception("mirrors not preserved");
            Console.WriteLine("ok   ownership-update (manual sacred, new appended, absent kept, mirrors preserved)"); pass++;

            // generated file feeds the plan: svc owned by team-z (external) => wave condition, not executable
            var fixtureO = Path.Combine(Path.GetTempPath(), "ua-own-fx-" + Guid.NewGuid().ToString("N")[..8]);
            var rcO = Ingest.Run(new[] { Path.Combine(scansO, "svc") }, fixtureO,
                Path.Combine(richO, "sidecars", "producer-evidence.v0.json"), upd, Path.Combine(richO, "sidecars", "delta.json"));
            if (rcO != 0) throw new Exception($"ingest with generated ownership exited {rcO}");
            var planO = LoadEngine(fixtureO).BuildPlan();
            var svcEntry = planO.Repos.First(r => r.Repo == "svc");
            if (svcEntry.Ownership != "external" || svcEntry.ActionType != "external-request-await") throw new Exception($"generated ownership did not flow into the plan ({svcEntry.Ownership}/{svcEntry.ActionType})");
            Console.WriteLine("ok   ownership-feeds-plan (generated file plans correctly)"); pass++;
            File.Delete(oi); File.Delete(ou); File.Delete(existing); File.Delete(upd); Directory.Delete(sub, true); Directory.Delete(fixtureO, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ownership-battery: {ex.Message}"); }

        // B1(b) E2E: scan-discovered producer merges into producer-evidence and drives the plan
        try
        {
            var richP = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var fixtureP = Path.Combine(Path.GetTempPath(), "ua-b1b-" + Guid.NewGuid().ToString("N")[..8]);
            var ownP = Path.Combine(Path.GetTempPath(), "ua-b1b-own-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(ownP, "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"corelib\",\"team\":\"team-a\"},{\"repo\":\"svc\",\"team\":\"team-a\"}]}");
            var prodP = Path.Combine(Path.GetTempPath(), "ua-b1b-prod-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(prodP, "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[{\"packageId\":\"Newtonsoft.Json\"}],\"producers\":[]}");
            var rcP = Ingest.Run(new[] { Path.Combine(richP, "scans", "corelib"), Path.Combine(richP, "scans", "svc") }, fixtureP, prodP, ownP, Path.Combine(richP, "sidecars-apply", "delta.json"));
            if (rcP != 0) throw new Exception($"ingest exited {rcP}");
            var pe = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureP, "input", "producer-evidence.v0.json"))).RootElement;
            var corelibProd = pe.GetProperty("producers").EnumerateArray()
                .FirstOrDefault(p2 => p2.GetProperty("repo").GetString() == "corelib" && p2.GetProperty("packageId").GetString() == "Contoso.Core");
            if (corelibProd.ValueKind == JsonValueKind.Undefined) throw new Exception("scan-discovered producer missing from merged producer-evidence");
            if (corelibProd.GetProperty("producedVersion").GetString() != "1.0.0") throw new Exception("producedVersion wrong");
            if (corelibProd.TryGetProperty("publicationStatus", out _)) throw new Exception("publicationStatus invented from a declaration");
            var planP = LoadEngine(fixtureP).BuildPlan();
            if (planP.Waves.Count != 2 || planP.Waves[0].ReleaseUnits[0].Repo != "corelib" || planP.Waves[1].ReleaseUnits[0].Repo != "svc")
                throw new Exception($"expected producer wave 1 (corelib) -> consumer wave 2 (svc); got {string.Join(",", planP.Waves.Select(w => w.Index + ":" + string.Join("/", w.ReleaseUnits.Select(u2 => u2.Repo))))}");
            Console.WriteLine("ok   b1b-producer-from-scan (PackageProduced -> producer-evidence -> producer wave, no hand-written sidecar)"); pass++;
            Directory.Delete(fixtureP, true); File.Delete(ownP); File.Delete(prodP);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL b1b-producer-from-scan: {ex.Message}"); }

        // unknown-repo visibility (2026-10-08 real-estate finding): repos with gaps and no observed edge
        // classify UNKNOWN and must still appear in repos[] and the summary — silence is not safety
        try
        {
            var richU = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var fixtureU = Path.Combine(Path.GetTempPath(), "ua-unk-" + Guid.NewGuid().ToString("N")[..8]);
            var ownU = Path.Combine(Path.GetTempPath(), "ua-unk-own-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(ownU, "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"svc\",\"team\":\"team-a\"},{\"repo\":\"legacy\",\"team\":\"team-a\"}]}");
            var prodU = Path.Combine(Path.GetTempPath(), "ua-unk-prod-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(prodU, "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[]}");
            if (Ingest.Run(new[] { Path.Combine(richU, "scans", "svc"), Path.Combine(richU, "scans", "legacy") }, fixtureU, prodU, ownU, Path.Combine(richU, "sidecars-apply", "delta.json")) != 0) throw new Exception("svc/legacy ingest failed");
            var planU = LoadEngine(fixtureU).BuildPlan();
            var unk = planU.Repos.FirstOrDefault(r => r.Repo == "legacy");
            if (unk is null) throw new Exception("legacy (gaps, no edge) is missing from repos[] — unknown repos must be visible");
            if (unk.Classification != "unknown") throw new Exception($"legacy classification expected unknown, got {unk.Classification}");
            if (planU.Waves.SelectMany(w => w.ReleaseUnits).Any(u2 => u2.Repo == "legacy")) throw new Exception("unknown repos are never scheduled");
            var reportU = Report.Render(planU);
            if (!reportU.Contains("1 unknown")) throw new Exception("report summary must count the unknown repo");
            Console.WriteLine("ok   unknown-repo-visibility (gaps + no edge => repos[] and summary, never silence)"); pass++;
            Directory.Delete(fixtureU, true); File.Delete(ownU); File.Delete(prodU);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL unknown-repo-visibility: {ex.Message}"); }

        // rev3 corollary (Codex P2 on PR #39): a CYCLE-STOP plan must not hide unknown repos either
        try
        {
            var fcyc = Path.Combine(fixturesRoot, "F-cyc-cycle-refusal");
            var sCyc = Path.Combine(Path.GetTempPath(), "ua-cycunk-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(sCyc, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(fcyc, "input"))) File.Copy(f, Path.Combine(sCyc, "input", Path.GetFileName(f)));
            var ow = Path.Combine(sCyc, "input", "ownership.v0.json");
            var own = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ow))!;
            own["ownerships"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(@"{ ""repo"": ""R-unk"", ""team"": ""team-a"" }")!);
            File.WriteAllText(ow, own.ToJsonString());
            var pePath = Path.Combine(sCyc, "input", "package-evidence.v0.json");
            var pe = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pePath))!;
            if (pe["scanCoverage"] is null) pe["scanCoverage"] = new System.Text.Json.Nodes.JsonArray();
            pe["scanCoverage"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(@"{ ""repo"": ""R-unk"", ""status"": ""gaps"", ""gaps"": [""synthetic gap""], ""notes"": [""synthetic scan note""] }")!);
            File.WriteAllText(pePath, pe.ToJsonString());
            var planC = LoadEngine(sCyc).BuildPlan();
            if (planC.Stop is null || planC.Stop.Reason != "CYCLE_DETECTED") throw new Exception("expected cycle stop");
            var unkC = planC.Repos.FirstOrDefault(r => r.Repo == "R-unk");
            if (unkC is null || unkC.Classification != "unknown") throw new Exception("cycle-stop plan must still show the unknown repo (rev3 corollary)");
            if (unkC.ScanNotes is not { Count: > 0 } || !unkC.ScanNotes.Contains("synthetic scan note")) throw new Exception("cycle-stop unknown entries must carry scanNotes (SPEC-015 parity with BuildRepo)");
            var repC = Report.Render(planC);
            if (!repC.Contains("1 unknown")) throw new Exception("cycle-stop report summary must count the unknown repo");
            Console.WriteLine("ok   unknown-repo-visibility-cycle (stop plans tell the whole truth too)"); pass++;
            Directory.Delete(sCyc, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL unknown-repo-visibility-cycle: {ex.Message}"); }

        // SPEC-015: package-relevant gaps vs compile-health notes — classifier + committed-scan outcomes
        try
        {
            var richG = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            string CoverageOf(string outDir)
            {
                var cov = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "input", "package-evidence.v0.json"))).RootElement.GetProperty("scanCoverage");
                return string.Join("|", cov.EnumerateArray().Select(c => $"{c.GetProperty("repo")}:{c.GetProperty("status")}:gaps={c.GetProperty("gaps").GetArrayLength()}:notes={(c.TryGetProperty("notes", out var n) ? n.GetArrayLength() : 0)}"));
            }
            // committed billing+shipping: compile noise -> notes; complete (acceptance 1a/3)
            var bs = Path.Combine(Path.GetTempPath(), "ua-g15a-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { Path.Combine(richG, "scans", "billing"), Path.Combine(richG, "scans", "shipping") }, bs,
                Path.Combine(richG, "sidecars-estate2", "producer-evidence.v0.json"), Path.Combine(richG, "sidecars-estate2", "ownership.v0.json"), Path.Combine(richG, "sidecars-estate2", "delta.json")) != 0) throw new Exception("billing/shipping ingest failed");
            var covBS = CoverageOf(bs);
            if (!covBS.Contains("billing:complete:gaps=0") || !covBS.Contains("shipping:complete:gaps=0")) throw new Exception($"billing/shipping must be complete with zero gaps: {covBS}");
            if (!covBS.Contains("notes=3")) throw new Exception($"compile-health notes expected (compiler/buildStatus/analysisLevel): {covBS}");
            Console.WriteLine("ok   gap-scope-complete (billing/shipping complete; compile noise as notes)"); pass++;
            Directory.Delete(bs, true);

            // committed svc: package-relevant gaps REMAIN (lockfile group + constraints); compile noise noted
            var sv = Path.Combine(Path.GetTempPath(), "ua-g15b-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { Path.Combine(richG, "scans", "svc") }, sv,
                Path.Combine(richG, "sidecars", "producer-evidence.v0.json"), Path.Combine(richG, "sidecars", "ownership.v0.json"), Path.Combine(richG, "sidecars", "delta.json")) != 0) throw new Exception("svc ingest failed");
            var covSv = JsonDocument.Parse(File.ReadAllText(Path.Combine(sv, "input", "package-evidence.v0.json"))).RootElement.GetProperty("scanCoverage")[0];
            if (covSv.GetProperty("status").GetString() != "gaps") throw new Exception("svc must stay gaps (real package problems)");
            var gapTexts = string.Join("\n", covSv.GetProperty("gaps").EnumerateArray().Select(g2 => g2.GetString()));
            if (!gapTexts.Contains("packages-lock-group-unsupported")) throw new Exception("package-relevant gaps missing");
            if (gapTexts.Contains("constraint not evidenced")) throw new Exception("CPM-correlated references must NOT stay gaps — the central pin IS the constraint (svc's Contoso.Core/Serilog references all correlate; the old behavior double-counted them as gaps while also emitting the pin facts, blocking not-affected forever)");
            if (gapTexts.Contains("CompilerDiagnostic")) throw new Exception("compile noise leaked into gaps");
            var noteTexts = string.Join("\n", covSv.GetProperty("notes").EnumerateArray().Select(g2 => g2.GetString()));
            if (!noteTexts.Contains("Compiler diagnostic") || !noteTexts.Contains("buildStatus")) throw new Exception("compile health not in notes");
            Console.WriteLine("ok   gap-scope-package-relevant (svc keeps real gaps; CPM-correlated constraints withdrawn; compile health noted)"); pass++;
            // the honest residual: a versionless reference with NO correlating central pin STAYS a gap
            {
                var scratchG = Path.Combine(Path.GetTempPath(), "ua-g15c-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(richG, "scans", "svc"), scratchG);
                // the appended rows belong to the snapshot they join — one revision, a project the scan declares, a target it declares (contract §25)
                var shaG = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratchG, "scan-manifest.json"))).RootElement.GetProperty("commitSha").GetString()!;
                File.AppendAllText(Path.Combine(scratchG, "facts.ndjson"), (
                    "{\"factId\":\"fact-nopin0001\",\"scanId\":\"scan-svc\",\"repo\":\"svc\",\"commitSha\":\"c1\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{\"filePath\":\"src/Worker/Worker.csproj\",\"startLine\":9,\"endLine\":9},\"properties\":{\"ecosystem\":\"nuget\",\"manifestKind\":\"csproj\",\"packageName\":\"NoPin.Package\",\"version\":\"\"}}\n" +
                    "{\"factId\":\"fact-nopinlock1\",\"scanId\":\"scan-svc\",\"repo\":\"svc\",\"commitSha\":\"c1\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{\"filePath\":\"src/Worker/packages.lock.json\",\"startLine\":9,\"endLine\":9,\"extractorId\":\"NuGetLockfileExtractor\",\"extractorVersion\":\"nuget-lockfile/0.1.0\"},\"properties\":{\"ecosystem\":\"nuget\",\"manifestKind\":\"packages.lock.json\",\"packageName\":\"NoPin.Package\",\"version\":\"1.0.0\",\"resolvedVersion\":\"1.0.0\",\"dependencyRelation\":\"direct\",\"lockfilePath\":\"src/Worker/packages.lock.json\",\"lockfileHash\":\"00000000000000000000000000000000\",\"targetFramework\":\"net8.0\",\"dependencyGroup\":\"lockfile\",\"sourceKind\":\"lockfile\"}}\n" +
                    "{\"factId\":\"fact-nolock001\",\"scanId\":\"scan-svc\",\"repo\":\"svc\",\"commitSha\":\"c1\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{\"filePath\":\"src/Worker/Worker.csproj\",\"startLine\":10,\"endLine\":10},\"properties\":{\"ecosystem\":\"nuget\",\"manifestKind\":\"csproj\",\"packageName\":\"NoLock.Package\",\"version\":\"\"}}\n").Replace("\"commitSha\":\"c1\"", $"\"commitSha\":\"{shaG}\"", StringComparison.Ordinal));
            var outG = Path.Combine(Path.GetTempPath(), "ua-g15c-out-" + Guid.NewGuid().ToString("N")[..8]);
                if (Ingest.Run(new[] { scratchG }, outG, Path.Combine(richG, "sidecars", "producer-evidence.v0.json"), Path.Combine(richG, "sidecars", "ownership.v0.json"), Path.Combine(richG, "sidecars", "delta.json")) != 0) throw new Exception("nopin ingest failed");
                var covG = JsonDocument.Parse(File.ReadAllText(Path.Combine(outG, "input", "package-evidence.v0.json"))).RootElement.GetProperty("scanCoverage")[0];
                var gapsG = string.Join("\n", covG.GetProperty("gaps").EnumerateArray().Select(g2 => g2.GetString()));
                if (!gapsG.Contains("constraint not evidenced: NoPin.Package")) throw new Exception("a versionless reference with no central pin must stay an honest gap: " + gapsG);
                // ...but a versionless row nothing corroborates is NOT consumer evidence: it raises the not-qualified diagnostic, never a constraint gap
                if (!gapsG.Contains("cannot establish consumption (NoLock.Package)") || gapsG.Contains("constraint not evidenced: NoLock.Package")) throw new Exception("an uncorroborated versionless row must read not-qualified, not 'constraint not evidenced': " + gapsG);
                ForceDelete(scratchG); ForceDelete(outG);
                Console.WriteLine("ok   gap-scope-nopin-residual (versionless + no pin = honest gap once a resolved dependency corroborates the row; an uncorroborated row = not qualified, never a constraint gap)"); pass++;
            }
            Directory.Delete(sv, true);

            // classifier rows: MSBuildRegistrationFailed (diagnosticKind join) + csharp.syntax (broken .cs) => notes; unknown shape stays gap
            var syn = Path.Combine(Path.GetTempPath(), "ua-g15c-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(syn);
            string Fact(string kindBlock, string rule, string msg) =>
                $"{{\"factId\":\"f-{rule}-{msg.GetHashCode():x}\",\"scanId\":\"s\",\"repo\":\"synth\",\"commitSha\":\"c\",\"factType\":\"AnalysisGap\",\"ruleId\":\"{rule}\",\"evidenceTier\":\"Tier4Unknown\",\"evidence\":{{\"filePath\":\".\",\"startLine\":1,\"endLine\":1}},\"properties\":{{{kindBlock}\"message\":\"{msg}\"}}}}";
            File.WriteAllText(Path.Combine(syn, "facts.ndjson"), string.Join("\n", new[]
            {
                Fact("\"diagnosticKind\":\"workspace\",\"gapKind\":\"MSBuildRegistrationFailed\",", "csharp.semantic.workspace.v1", "msbuild failed to register"),
                Fact("", "csharp.syntax.declarations.v1", "broken cs file"),
                Fact("", "some.future.rule.v1", "an unknown shape"),
            }) + "\n");
            File.Copy(Path.Combine(richG, "sidecars-estate2", "delta.json"), Path.Combine(syn, "delta.json"));
            var synOut = Path.Combine(Path.GetTempPath(), "ua-g15d-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { syn }, synOut, null, null, null) != 0) throw new Exception("synthetic ingest failed");
            var covSyn = JsonDocument.Parse(File.ReadAllText(Path.Combine(synOut, "input", "package-evidence.v0.json"))).RootElement.GetProperty("scanCoverage")[0];
            var synGaps = string.Join("\n", covSyn.GetProperty("gaps").EnumerateArray().Select(g2 => g2.GetString()));
            var synNotes = string.Join("\n", covSyn.GetProperty("notes").EnumerateArray().Select(g2 => g2.GetString()));
            if (!synNotes.Contains("msbuild failed") || !synNotes.Contains("broken cs file")) throw new Exception("workspace-kind and syntax facts must be notes");
            if (!synGaps.Contains("an unknown shape")) throw new Exception("unknown shape must default to Gap");
            Console.WriteLine("ok   gap-scope-classifier (workspace-kind, syntax => notes; unknown => gap)"); pass++;
            Directory.Delete(syn, true); Directory.Delete(synOut, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL gap-scope: {ex.Message}"); }

        // SPEC-015 round-1: combined snapshots keep every manifest's problems; cycle plans carry notes
        try
        {
            var richR = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            // two snapshots of svc: second manifest carries its own knownGaps entry (opaque => Gap)
            var snap1 = Path.Combine(Path.GetTempPath(), "ua-g15-s1-" + Guid.NewGuid().ToString("N")[..8]);
            var snap2 = Path.Combine(Path.GetTempPath(), "ua-g15-s2-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(richR, "scans", "svc"), snap1);
            CopyDir(Path.Combine(richR, "scans", "svc"), snap2);
            var m2 = Path.Combine(snap2, "scan-manifest.json");
            var manifest2 = JsonDocument.Parse(File.ReadAllText(m2)).RootElement.Clone();
            // append an opaque knownGap ONLY to the second snapshot's manifest
            File.WriteAllText(m2, File.ReadAllText(m2).TrimEnd().TrimEnd('}') + ",\"knownGaps\":[\"opaque scanner declaration from snapshot 2\"]}");
            var outR = Path.Combine(Path.GetTempPath(), "ua-g15-out-" + Guid.NewGuid().ToString("N")[..8]);
            var rcR = Ingest.Run(new[] { snap1, snap2 }, outR, Path.Combine(richR, "sidecars", "producer-evidence.v0.json"), Path.Combine(richR, "sidecars", "ownership.v0.json"), Path.Combine(richR, "sidecars", "delta.json"));
            if (rcR != 0) throw new Exception($"combined-snapshot ingest exited {rcR}");
            var covR = JsonDocument.Parse(File.ReadAllText(Path.Combine(outR, "input", "package-evidence.v0.json"))).RootElement.GetProperty("scanCoverage")[0];
            var gapTextsR = string.Join("\n", covR.GetProperty("gaps").EnumerateArray().Select(g2 => g2.GetString()));
            if (!gapTextsR.Contains("opaque scanner declaration from snapshot 2")) throw new Exception("second manifest's knownGaps entry vanished");
            Console.WriteLine("ok   gap-scope-combined-snapshots (every manifest classified)"); pass++;
            Directory.Delete(snap1, true); Directory.Delete(snap2, true); Directory.Delete(outR, true);

            // cycle-stop plan carries scanNotes (BuildRepo parity in CyclePlan)
            var cyc = Path.Combine(Path.GetTempPath(), "ua-g15-cyc-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(cyc, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(fixturesRoot, "F-cyc-cycle-refusal", "input"))) File.Copy(f, Path.Combine(cyc, "input", Path.GetFileName(f)));
            var cycCov = Path.Combine(cyc, "input", "package-evidence.v0.json");
            var cycNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cycCov))!;
            foreach (var entry in cycNode!["scanCoverage"]!.AsArray())
                if (entry!["repo"]!.GetValue<string>() == "R1")
                { entry["notes"] = new System.Text.Json.Nodes.JsonArray("scan buildStatus: FailedOrPartial"); break; }
            File.WriteAllText(cycCov, cycNode.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            var planCyc = LoadEngine(cyc).BuildPlan();
            var r1 = planCyc.Repos.First(r => r.Repo == "R1");
            if (r1.ScanNotes is not { Count: 1 } || r1.ScanNotes![0] != "scan buildStatus: FailedOrPartial") throw new Exception("cycle plan lost coverage notes");
            Console.WriteLine("ok   gap-scope-cycle-notes (CyclePlan carries scanNotes)"); pass++;
            Directory.Delete(cyc, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL gap-scope-round1: {ex.Message}"); }

        // SPEC-016: --sanitized — adversarial redactor cases + e2e through Main
        try
        {
            Redact.Enable("Contoso"); // UA_REDACT for the adversarial set; disabled again after
            var samples = new (string In, Func<string, bool> Ok)[]
            {
                (@"C:\Users\jdoe\work\svc\Directory.Packages.props", o => o.Contains("[path:Directory.Packages.props#") && !o.Contains("jdoe")),
                (@"\\fileserver\drop\scan", o => o.Contains("[path:scan#") && !o.Contains("fileserver")),
                ("/home/jdoe/estate/scans", o => o.Contains("[path:scans#") && !o.Contains("jdoe")),
                ("https://git.internal.corp/org/repo/pulls", o => o.Contains("[url#") && !o.Contains("internal.corp")),
                ("https://user:token@github.com/org/repo", o => o.Contains("[url#") && !o.Contains("token")), // allowlisted host, credential parts -> redacted
                ("https://github.com/joefeser/upgrade-authority", o => o == "https://github.com/joefeser/upgrade-authority"), // clean allowlisted URL passes
                ("git@git.internal.corp:org/repo.git", o => o.Contains("[url#") && !o.Contains("internal.corp")),
                ("jdoe@company.internal", o => o.Contains("[email#") && !o.Contains("jdoe") && !o.Contains("company.internal")), // email whole, not partial
                ("Resolving Contoso.Core for ContosoCorp", o => !o.Contains("Contoso") && o.Contains("[tok#")), // UA_REDACT substring, case-insensitive
                ("src/Api/packages.lock.json", o => o == "src/Api/packages.lock.json"), // repo-relative passes
                ("ua/wave-1/Some.Package-1.0.0-to-2.0.0", o => !o.Contains('[')), // branch names untouched (no UA_REDACT hit)
                ("deadbeefdeadbeefdeadbeefdeadbeefdeadbeef", o => !o.Contains('[')), // hex passes
                ("origin host 'ghe' differs", o => o.Contains("[host#") || o.Contains("'ghe'") == false), // single-label host in quoted anchor redacts
                ("base host '10.0.0.5' set", o => !o.Contains("10.0.0.5")),
                // PR37 round-1 regressions
                (@"/tmp/scan jdoe/no-such-scan", o => o.Contains("[path:") && !o.Contains("jdoe")), // Q1: path with a SPACE
                (@"/tmp/scan jdoe/dir with spaces/facts.ndjson", o => o.Contains("[path:") && !o.Contains("jdoe") && !o.Contains("with spaces")),
                ("HTTPS://git.internal.corp/org/repo", o => o.Contains("[url#") && !o.Contains("internal")), // Q3: uppercase scheme
                ("unassigned: git.corp.example/org/repo", o => !o.Contains("corp.example")), // Q2: unquoted repo key
                ("conflicting facts in git.corp.example/org/repo", o => !o.Contains("corp.example")),
                ("origin host 'git.internal.corp:8443' differs", o => !o.Contains("8443") && !o.Contains("internal")), // Q5: dotted host + port in the real message shape
                ("API base host '10.0.0.5:8443' set", o => !o.Contains("10.0.0.5")),
            };
            foreach (var (input, ok) in samples)
            {
                var once = Redact.Apply(input);
                var twice = Redact.Apply(input);
                if (once != twice) throw new Exception($"hash instability for: {input[..Math.Min(30, input.Length)]}");
                if (!ok(once)) throw new Exception($"redaction failed for: {input[..Math.Min(40, input.Length)]} => {once}");
            }
            Redact.Enabled = false;
            Console.WriteLine("ok   sanitized-redactor (adversarial cases + hash stability)"); pass++;

            // e2e: failing ingest with a fake-username path -> stderr carries [path: marker, never the username
            var savedErr = Console.Error; var savedRedact = Redact.Enabled;
            var errCapture = new System.IO.StringWriter();
            Console.SetError(errCapture);
            Redact.Enable(null);
            var rcS = Main(new[] { "ingest", "/tmp/ua-fakeuser-jdoe/no-such-scan", "--out", "/tmp/ua-x9", "--sanitized" });
            Console.SetError(savedErr); Redact.Enabled = savedRedact;
            var cap = errCapture.ToString();
            if (rcS != 1) throw new Exception($"expected exit 1, got {rcS}");
            if (cap.Contains("jdoe")) throw new Exception("username leaked in sanitized e2e");
            if (!cap.Contains("[path:")) throw new Exception("path marker missing in sanitized e2e");
            // e2e: UA_REDACT substring never survives
            Console.SetError(errCapture = new System.IO.StringWriter());
            Redact.Enable("fakeuser");
            Main(new[] { "ingest", "/tmp/ua-fakeuser-jdoe/no-such-scan", "--out", "/tmp/ua-x9", "--sanitized" });
            Console.SetError(savedErr); Redact.Enabled = false;
            if (errCapture.ToString().Contains("fakeuser", StringComparison.OrdinalIgnoreCase)) throw new Exception("UA_REDACT token leaked in e2e");
            Console.WriteLine("ok   sanitized-e2e (Main-level: username + UA_REDACT never leak)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL sanitized: {ex.Message}"); }
        finally { Redact.Enabled = false; }

        // stdout encoding contract: report/plan must arrive as UTF-8 bytes even when stdout is a pipe
        // (Windows defaults redirected console output to the OEM codepage — a real work-machine
        // report.md came out garbled; Main forces UTF-8, this case pins it through a real child pipe)
        try
        {
            var exe = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var f9 = Path.Combine(fixturesRoot, "F9-multi-lockfile-disagreement");
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
            psi.ArgumentList.Add("report"); psi.ArgumentList.Add(f9);
            psi.StandardOutputEncoding = System.Text.Encoding.Latin1; // byte-transparent: what the pipe carried, as chars
            using var p = System.Diagnostics.Process.Start(psi)!;
            var raw = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30000);
            if (p.ExitCode != 0) throw new Exception($"child report exited {p.ExitCode}");
            var arrow = "\u00E2\u0086\u0092"; // UTF-8 bytes e2 86 92 seen through Latin1 glasses
            if (!raw.Contains("# Impact plan:") || !raw.Contains(arrow)) throw new Exception("piped stdout is not UTF-8 (the → did not arrive as bytes e2 86 92)");
            Console.WriteLine("ok   stdout-utf8-redirected (→ survives a pipe as e2 86 92)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL stdout-utf8-redirected: {ex.Message}"); }

        // SPEC-017: ua scan-estate + estate scope + --out — offline battery (stub scanner seam, local bare origins).
        // Layout per case: <root>/repos/<name> checkouts, <root>/origins/<name>.git bare remotes — origins
        // live OUTSIDE the repos root so the wrapper never sees them as candidates.
        string EstateRepo(string root, string name)
        {
            var dir = Path.Combine(root, "repos", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "README.md"), "# " + name + "\n");
            Push.Git(dir, "init -q .", out _, out _);
            Push.Git(dir, "config user.email ua@test", out _, out _);
            Push.Git(dir, "config user.name ua-selftest", out _, out _);
            Push.Git(dir, "add -A", out _, out _);
            Push.Git(dir, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(dir, "branch -m main", out _, out _);
            Directory.CreateDirectory(Path.Combine(root, "origins"));
            var bare = Path.Combine(root, "origins", name + ".git");
            Push.Git(root, $"clone -q --bare \"{dir}\" \"{bare}\"", out _, out _);
            Push.Git(dir, $"remote add origin \"{bare}\"", out _, out _);
            Push.Git(dir, "push -q -u origin main", out _, out _);
            return dir;
        }
        int StubScanner(ScanEstate.ScanRequest r)
        {
            Directory.CreateDirectory(r.ScanOutDir);
            var n = string.IsNullOrEmpty(r.RepoName) ? Path.GetFileName(r.RepoPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : r.RepoName;
            File.WriteAllText(Path.Combine(r.ScanOutDir, "facts.ndjson"),
                $"{{\"factId\":\"fact-stub-{n}\",\"scanId\":\"scan-stub\",\"repo\":\"{n}\",\"commitSha\":\"{r.HeadSha}\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{{\"filePath\":\"src/App/App.csproj\",\"startLine\":4,\"endLine\":4}},\"properties\":{{\"ecosystem\":\"nuget\",\"manifestKind\":\"packagereference\",\"packageName\":\"Newtonsoft.Json\",\"version\":\"12.0.3\"}}}}\n" +
                $"{{\"factId\":\"fact-stub-lock-{n}\",\"scanId\":\"scan-stub\",\"repo\":\"{n}\",\"commitSha\":\"{r.HeadSha}\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{{\"filePath\":\"src/App/packages.lock.json\",\"startLine\":5,\"endLine\":5,\"extractorId\":\"NuGetLockfileExtractor\",\"extractorVersion\":\"nuget-lockfile/0.1.0\"}},\"properties\":{{\"ecosystem\":\"nuget\",\"manifestKind\":\"packages.lock.json\",\"packageName\":\"Newtonsoft.Json\",\"version\":\"12.0.3\",\"resolvedVersion\":\"12.0.3\",\"dependencyRelation\":\"direct\",\"lockfilePath\":\"src/App/packages.lock.json\",\"lockfileHash\":\"00000000000000000000000000000000\",\"targetFramework\":\"net8.0\",\"dependencyGroup\":\"lockfile\",\"sourceKind\":\"lockfile\"}}}}\n" +
                $"{{\"factId\":\"fact-stub-project-{n}\",\"scanId\":\"scan-stub\",\"repo\":\"{n}\",\"commitSha\":\"{r.HeadSha}\",\"projectPath\":\"src/App/App.csproj\",\"factType\":\"ProjectDeclared\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{{\"filePath\":\"src/App/App.csproj\",\"startLine\":1,\"endLine\":1,\"extractorId\":\"ProjectFileExtractor\",\"extractorVersion\":\"project-file/0.4.2\"}},\"properties\":{{\"path\":\"src/App/App.csproj\"}}}}\n" +
                $"{{\"factId\":\"fact-stub-tfm-{n}\",\"scanId\":\"scan-stub\",\"repo\":\"{n}\",\"commitSha\":\"{r.HeadSha}\",\"projectPath\":\"src/App/App.csproj\",\"factType\":\"TargetFrameworkDeclared\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{{\"filePath\":\"src/App/App.csproj\",\"startLine\":1,\"endLine\":1,\"extractorId\":\"ProjectFileExtractor\",\"extractorVersion\":\"project-file/0.4.2\"}},\"properties\":{{\"targetFramework\":\"net8.0\"}}}}\n");

            File.WriteAllText(Path.Combine(r.ScanOutDir, "scan-manifest.json"),
                $"{{\"scanId\":\"scan-stub\",\"repoName\":\"{n}\",\"remoteUrl\":null,\"branch\":\"main\",\"commitSha\":\"{r.HeadSha}\",\"scannerVersion\":\"stub\",\"buildStatus\":\"Succeeded\",\"knownGaps\":[]}}\n");
            return 0;
        }
        JsonDocument SEManifest(string outDir) => JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "scan-estate.v1.json")));

        // A checked-in manifest is inventory, not build proof. Refreshing another
        // repo must not evict a stable satellite just because it had output at checkout.
        var satelliteRoot = Path.Combine(Path.GetTempPath(), "ua-sat-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            EstateRepo(satelliteRoot, "other");
            EstateRepo(satelliteRoot, "empty");
            var tracked = EstateRepo(satelliteRoot, "tracked");
            Directory.CreateDirectory(Path.Combine(tracked, "bin"));
            File.WriteAllText(Path.Combine(tracked, "bin", "App.deps.json"), "{}");
            foreach (var cmd in new[] { "add -f bin/App.deps.json", "commit -qm tracked", "push -q origin main" })
                if (Push.Git(tracked, cmd, out _, out var err) != 0) throw new Exception(err);

            var output = Path.Combine(satelliteRoot, "out");
            foreach (var target in new string?[] { null, "other" })
            {
                if (ScanEstate.Run(Path.Combine(satelliteRoot, "repos"), output, null, null, "team-a", false,
                    Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner,
                    worktreeMode: true, worktreeRoot: Path.Combine(satelliteRoot, "work"), indexDepsJson: true,
                    alwaysWorktree: true, rescanOnly: target) != 0) throw new Exception("scan failed");
                using var evidence = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "fixture", "input", "package-evidence.v0.json")));
                var names = evidence.RootElement.GetProperty("scanCoverage").EnumerateArray()
                    .Select(r => r.GetProperty("repo").GetString()).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                if (!names.SequenceEqual(new[] { "empty", "other", "tracked" }))
                    throw new Exception($"coverage after {target ?? "full"} refresh: {string.Join(",", names)}");
                if (target is null) continue;
                using var receipt = SEManifest(output);
                foreach (var name in new[] { "empty", "tracked" })
                {
                    var row = receipt.RootElement.GetProperty("repos").EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);
                    var meta = JsonSerializer.Deserialize<ScanEstate.CacheMeta>(File.ReadAllText(Path.Combine(output, "scans", name, "scan-estate.json")))!;
                    if (row.GetProperty("status").GetString() != "rescan-bypassed" || meta.BuiltRevision is not null ||
                        (name == "tracked" ? meta.BuildFreshness != "stale" || !ScanEstate.HasContentFingerprint(meta.DepsFingerprint)
                                           : meta.BuildFreshness != "none" || meta.DepsFingerprint is not null))
                        throw new Exception($"incorrect no-build cache for {name}");
                }
            }
            Console.WriteLine("ok   estate-satellite-selective"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL estate-satellite-selective: {ex.Message}"); }
        finally { ForceDelete(satelliteRoot); }

        // 1. happy path: bootstrap + chain + byte equivalence with the manual runbook §4 sequence
        var seRoot1 = Path.Combine(Path.GetTempPath(), "ua-se1-" + Guid.NewGuid().ToString("N")[..8]);
        var seOut1 = Path.Combine(Path.GetTempPath(), "ua-se1-out-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(seRoot1);
            EstateRepo(seRoot1, "alpha");
            EstateRepo(seRoot1, "beta");
            var rc1 = ScanEstate.Run(Path.Combine(seRoot1, "repos"), seOut1, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner);
            if (rc1 != 0) throw new Exception($"scan-estate exited {rc1}");
            foreach (var n in new[] { "alpha", "beta" })
                foreach (var f in new[] { "facts.ndjson", "scan-manifest.json", "scan-estate.json" })
                    if (!File.Exists(Path.Combine(seOut1, "scans", n, f))) throw new Exception($"missing scans/{n}/{f}");
            var delta1 = File.ReadAllText(Path.Combine(seOut1, "delta.json"));
            if (!delta1.Contains("\"packageName\": \"Newtonsoft.Json\"") || !delta1.Contains("\"oldVersion\": \"12.0.3\"") || !delta1.Contains("\"newVersion\": \"13.0.3\""))
                throw new Exception("delta template wrong");
            var prod1 = File.ReadAllText(Path.Combine(seOut1, "producer-evidence.v0.json"));
            if (!prod1.Contains("Newtonsoft.Json")) throw new Exception("producer template missing the delta target");
            var own1 = File.ReadAllText(Path.Combine(seOut1, "ownership.v0.json"));
            if (!own1.Contains("\"repo\": \"alpha\"") || !own1.Contains("\"repo\": \"beta\"") || !own1.Contains("\"team\": \"team-a\"")) throw new Exception("ownership init wrong");
            // equivalence: manual sequence over the same scans, same sidecars (SPEC-017 §7.1)
            var manual1 = Path.Combine(Path.GetTempPath(), "ua-se1-man-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { Path.Combine(seOut1, "scans", "alpha"), Path.Combine(seOut1, "scans", "beta") }, manual1,
                Path.Combine(seOut1, "producer-evidence.v0.json"), Path.Combine(seOut1, "ownership.v0.json"), Path.Combine(seOut1, "delta.json")) != 0)
                throw new Exception("manual ingest failed");
            (string, string)[] FilesOf(string d) => Directory.GetFiles(Path.Combine(d, "input")).OrderBy(f => f, StringComparer.Ordinal).Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToArray();
            if (!FilesOf(seOut1 + "/fixture").SequenceEqual(FilesOf(manual1))) throw new Exception("wrapper fixture differs from the manual sequence");
            var planText1 = File.ReadAllText(Path.Combine(seOut1, "plan.json"));
            var reportText1 = File.ReadAllText(Path.Combine(seOut1, "report.md"));
            if (planText1 != Canonical.Write(LoadEngine(Path.Combine(seOut1, "fixture")).BuildPlan())) throw new Exception("plan.json not canonical bytes");
            if (reportText1 != Report.Render(LoadEngine(Path.Combine(seOut1, "fixture")).BuildPlan())) throw new Exception("report.md not canonical bytes");
            if (!reportText1.Contains("- Repositories: 2 affected")) throw new Exception("expected 2 affected stub repos");
            using (var m1 = SEManifest(seOut1))
                if (m1.RootElement.GetProperty("repos").EnumerateArray().Any(e => e.GetProperty("status").GetString() != "scanned"))
                    throw new Exception("manifest: both repos must be scanned on first run");
            // argv composition (seam contract): scan --repo <abs> --out <dir> + excludes in order
            var argv = ScanEstate.ComposeScanArgs(new ScanEstate.ScanRequest { RepoPath = "/r", ScanOutDir = "/o", HeadSha = "h", Excludes = new[] { "a/**", "b/**" } });
            if (!argv.SequenceEqual(new[] { "scan", "--repo", "/r", "--out", "/o", "--exclude", "a/**", "--exclude", "b/**" })) throw new Exception("scan argv shape wrong");
            Console.WriteLine("ok   scan-estate-happy-path (bootstrap + chain + manual-sequence equivalence)"); pass++;
            Directory.Delete(manual1, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-happy-path: {ex.Message}"); }
        finally { ForceDelete(seRoot1); if (Directory.Exists(seOut1)) ForceDelete(seOut1); }

        // 1b. estate-first delta-less: no delta.json, no --delta-* flags → scans+sidecars+ingest COMPLETE,
        // plan/report skipped with teaching note (live finding 2026-10-21: a finished 130-repo rescan
        // errored at the last step demanding the delta trio — the estate-first flow never has one)
        var seRoot1b = Path.Combine(Path.GetTempPath(), "ua-se1b-" + Guid.NewGuid().ToString("N")[..8]);
        var seOut1b = Path.Combine(Path.GetTempPath(), "ua-se1b-out-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(seRoot1b);
            EstateRepo(seRoot1b, "alpha");
            var rc1b = ScanEstate.Run(Path.Combine(seRoot1b, "repos"), seOut1b, null, null, "team-a", false, Array.Empty<string>(), null, null, null, StubScanner);
            if (rc1b != 0) throw new Exception($"delta-less scan-estate exited {rc1b} (must complete)");
            if (File.Exists(Path.Combine(seOut1b, "delta.json"))) throw new Exception("delta.json must NOT be templated when flags are absent");
            if (File.Exists(Path.Combine(seOut1b, "plan.json")) || File.Exists(Path.Combine(seOut1b, "report.md"))) throw new Exception("plan/report must be skipped delta-less");
            if (!Directory.Exists(Path.Combine(seOut1b, "fixture", "input"))) throw new Exception("fixture must be built delta-less");
            var prod1b = File.ReadAllText(Path.Combine(seOut1b, "producer-evidence.v0.json"));
            if (prod1b.Contains("Newtonsoft.Json")) throw new Exception("producer template must be empty (no delta target to seed)");
            // partial flags stay a typed operator error, not a silent delta-less run
            var rc1c = ScanEstate.Run(Path.Combine(seRoot1b, "repos"), seOut1b + "-c", null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", null, "13.0.3", StubScanner);
            if (rc1c == 0) throw new Exception("partial --delta-* flags must stay a typed error");
            Console.WriteLine("ok   scan-estate-delta-less (estate-first completes; plan/report teach inputs; partial flags still error)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-delta-less: {ex.Message}"); }
        finally { ForceDelete(seRoot1b); if (Directory.Exists(seOut1b)) ForceDelete(seOut1b); if (Directory.Exists(seOut1b + "-c")) ForceDelete(seOut1b + "-c"); }

        // 1c. remote fallback (live 2026-10-21: SSH blocked at work, operator carries an https twin remote):
        // a single non-origin remote scans with a warning; ssh/https forms of the SAME repo fold to one
        // identity; multiple remotes without origin still refuses (never guess which is authoritative)
        var seRoot1c = Path.Combine(Path.GetTempPath(), "ua-se1c-" + Guid.NewGuid().ToString("N")[..8]);
        var seOut1c = Path.Combine(Path.GetTempPath(), "ua-se1c-out-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(seRoot1c);
            var repo1c = EstateRepo(seRoot1c, "norepo-origin");
            Push.Git(repo1c, "remote rename origin work", out _, out _); // exactly one remote, not named origin
            if (!ScanEstate.SameRepository("git@github.com:org/rep.git", "https://github.com/org/rep.git")) throw new Exception("ssh/https transport folding failed");
            if (ScanEstate.SameRepository("https://github.com/org/rep.git", "https://github.com/org/rep2.git")) throw new Exception("different repos must never fold");
            if (ScanEstate.SameRepository("https://github.com/org/Rep.git", "https://github.com/org/rep.git")) throw new Exception("case-variant paths are distinct repos and must not fold");
            var origErr1c = Console.Error; var sw1c = new StringWriter(); Console.SetError(sw1c);
            int rc1c;
            try { rc1c = ScanEstate.Run(Path.Combine(seRoot1c, "repos"), seOut1c, null, null, "team-a", false, Array.Empty<string>(), null, null, null, StubScanner); }
            finally { Console.SetError(origErr1c); }
            if (rc1c != 0) throw new Exception($"single non-origin remote must scan (exit {rc1c})");
            if (!sw1c.ToString().Contains("no origin remote")) throw new Exception("fallback warning missing from output");
            using (var m1c = SEManifest(seOut1c))
                if (!m1c.RootElement.GetProperty("repos").EnumerateArray().Any(e => e.GetProperty("status").GetString() == "scanned"))
                    throw new Exception("repo must be scanned via the only remote");
            Push.Git(repo1c, "remote add other https://example.invalid/x.git", out _, out _); // now ambiguous
            var seOut1c2 = seOut1c + "-2";
            var rc1c2 = ScanEstate.Run(Path.Combine(seRoot1c, "repos"), seOut1c2, null, null, "team-a", false, Array.Empty<string>(), "Polly", "8.0.0", "8.6.6", StubScanner);
            if (rc1c2 == 0) throw new Exception("multi-remote without origin must refuse");
            using (var m1c2 = SEManifest(seOut1c2))
                if (!m1c2.RootElement.GetProperty("repos").EnumerateArray().Any(e => e.GetProperty("status").GetString() == "skipped" && (e.GetProperty("reason").GetString() ?? "").Contains("ambiguous")))
                    throw new Exception("ambiguity skip reason missing");
            Console.WriteLine("ok   scan-estate-remote-fallback (single non-origin remote scans with warning; transports fold per repo; ambiguous multi-remote refuses)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-remote-fallback: {ex.Message}"); }
        finally { ForceDelete(seRoot1c); if (Directory.Exists(seOut1c)) ForceDelete(seOut1c); if (Directory.Exists(seOut1c + "-2")) ForceDelete(seOut1c + "-2"); }

        // 1d. ownership preflight: missing ownership + no --self must refuse BEFORE any scanning —
        // a long run may never finish its work and stop at the last step (live 2026-10-21)
        var seRoot1d = Path.Combine(Path.GetTempPath(), "ua-se1d-" + Guid.NewGuid().ToString("N")[..8]);
        var seOut1d = Path.Combine(Path.GetTempPath(), "ua-se1d-out-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(seRoot1d);
            EstateRepo(seRoot1d, "alpha");
            var rc1d = ScanEstate.Run(Path.Combine(seRoot1d, "repos"), seOut1d, null, null, null, false, Array.Empty<string>(), "P", "1", "2", StubScanner);
            if (rc1d == 0) throw new Exception("missing ownership + no --self must refuse");
            if (Directory.Exists(Path.Combine(seOut1d, "scans"))) throw new Exception("preflight must fire BEFORE any scanning (no scans dir may exist)");
            Console.WriteLine("ok   scan-estate-ownership-preflight (bootstrap precondition checked before any work)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-ownership-preflight: {ex.Message}"); }
        finally { ForceDelete(seRoot1d); if (Directory.Exists(seOut1d)) ForceDelete(seOut1d); }

        // 2. incremental: zero rescans when nothing changed; exactly the bumped repo rescans
        try
        {
            var root2 = Path.Combine(Path.GetTempPath(), "ua-se2-" + Guid.NewGuid().ToString("N")[..8]);
            var out2 = Path.Combine(Path.GetTempPath(), "ua-se2-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root2);
            var beta2 = EstateRepo(root2, "beta");
            EstateRepo(root2, "alpha");
            if (ScanEstate.Run(Path.Combine(root2, "repos"), out2, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner) != 0) throw new Exception("first run failed");
            var planBefore = File.ReadAllText(Path.Combine(out2, "plan.json"));
            var calls = 0;
            int Count(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root2, "repos"), out2, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", Count) != 0) throw new Exception("re-run failed");
            if (calls != 0) throw new Exception($"no-change re-run performed {calls} scans");
            if (File.ReadAllText(Path.Combine(out2, "plan.json")) != planBefore) throw new Exception("plan bytes changed on a no-op re-run");
            using (var m2 = SEManifest(out2))
                if (!m2.RootElement.GetProperty("repos").EnumerateArray().All(e => e.GetProperty("status").GetString() == "reused"))
                    throw new Exception("manifest: no-op re-run must be all reused");
            // bump beta to a new trunk-tip commit -> exactly beta rescans
            File.WriteAllText(Path.Combine(beta2, "bump.txt"), "x");
            Push.Git(beta2, "add -A", out _, out _);
            Push.Git(beta2, "-c user.email=ua@test -c user.name=ua commit -qm bump", out _, out _);
            Push.Git(beta2, "push -q origin main", out _, out _);
            calls = 0;
            if (ScanEstate.Run(Path.Combine(root2, "repos"), out2, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", Count) != 0) throw new Exception("post-bump run failed");
            if (calls != 1) throw new Exception($"bump run performed {calls} scans, expected exactly 1");
            using (var m2b = SEManifest(out2))
            {
                var byName = m2b.RootElement.GetProperty("repos").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString(), e => e.GetProperty("status").GetString());
                if (byName["beta"] != "scanned" || byName["alpha"] != "reused") throw new Exception($"statuses: {string.Join(",", byName.Select(kv => kv.Key + "=" + kv.Value))}");
            }
            Console.WriteLine("ok   scan-estate-incremental (0 rescans; bumped repo alone rescans)"); pass++;
            ForceDelete(root2); ForceDelete(out2);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-incremental: {ex.Message}"); }

        // 3. freshness: the safe-pull default rescues a behind+clean+on-trunk checkout (scanned in place);
        // under --never-ff-or-pull the skip path is preserved exactly (skip reason, no scan, --allow-stale)
        try
        {
            var root3 = Path.Combine(Path.GetTempPath(), "ua-se3-" + Guid.NewGuid().ToString("N")[..8]);
            var out3 = Path.Combine(Path.GetTempPath(), "ua-se3-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root3);
            var gamma = EstateRepo(root3, "gamma");
            void MoveGammaBack()
            {
                // push ahead, then move the checkout back -> behind without dirtying
                File.WriteAllText(Path.Combine(gamma, "ahead.txt"), "x");
                Push.Git(gamma, "add -A", out _, out _);
                Push.Git(gamma, "-c user.email=ua@test -c user.name=ua commit -qm ahead", out _, out _);
                Push.Git(gamma, "push -q origin main", out _, out _);
                Push.Git(gamma, "reset -q --hard HEAD~1", out _, out _);
            }
            MoveGammaBack();
            var cap3 = new System.IO.StringWriter(); var savedErr3 = Console.Error;
            Console.SetError(cap3);
            var rc3 = ScanEstate.Run(Path.Combine(root3, "repos"), out3, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner);
            Console.SetError(savedErr3);
            if (rc3 != 0) throw new Exception($"behind+clean+on-trunk must be PULLED and scanned under the safe-pull default (exited {rc3})");
            if (!cap3.ToString().Contains("pull   gamma")) throw new Exception("the safe-pull line must print for the rescued repo");
            if (!File.Exists(Path.Combine(out3, "scans", "gamma", "facts.ndjson"))) throw new Exception("the pulled repo must be scanned");
            // move gamma behind again; the flag restores the untouched-checkout contract: skip, not pull
            MoveGammaBack();
            var cap3b = new System.IO.StringWriter();
            Console.SetError(cap3b);
            var rc3b = ScanEstate.Run(Path.Combine(root3, "repos"), out3, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, neverFfOrPull: true);
            Console.SetError(savedErr3);
            if (rc3b != 1) throw new Exception($"all-skipped single-repo run must exit 1 (0 fresh); got {rc3b}");
            using (var m3 = SEManifest(out3))
            {
                var e3 = m3.RootElement.GetProperty("repos")[0];
                if (e3.GetProperty("status").GetString() != "skipped" || !e3.GetProperty("reason").GetString()!.Contains("is not at origin/main tip"))
                    throw new Exception($"stale skip wrong: {e3.GetRawText()}");
            }
            if (cap3b.ToString().Contains("pull   gamma")) throw new Exception("--never-ff-or-pull must not pull");
            var rc3c = ScanEstate.Run(Path.Combine(root3, "repos"), out3, null, null, "team-a", true, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, neverFfOrPull: true);
            if (rc3c != 0) throw new Exception("allow-stale run failed");
            Console.WriteLine("ok   scan-estate-stale-skip (safe-pull rescues behind+clean by default; flag preserves the skip + --allow-stale path)"); pass++;
            ForceDelete(root3); ForceDelete(out3);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-stale-skip: {ex.Message}"); }

        // 4. dirty tree: skipped; --allow-stale scans (marked stale); clean re-run RESCANS (never silent reuse)
        try
        {
            var root4 = Path.Combine(Path.GetTempPath(), "ua-se4-" + Guid.NewGuid().ToString("N")[..8]);
            var out4 = Path.Combine(Path.GetTempPath(), "ua-se4-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root4);
            EstateRepo(root4, "dirty");
            File.WriteAllText(Path.Combine(root4, "repos", "dirty", "junk.txt"), "untracked");
            if (ScanEstate.Run(Path.Combine(root4, "repos"), out4, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner) != 1) throw new Exception("dirty single-repo run must exit 1 (0 fresh)");
            using (var m4 = SEManifest(out4))
                if (m4.RootElement.GetProperty("repos")[0].GetProperty("reason").GetString() != "working tree not clean (uncommitted or untracked changes; --allow-stale to scan anyway)")
                    throw new Exception("dirty reason wrong");
            if (ScanEstate.Run(Path.Combine(root4, "repos"), out4, null, null, "team-a", true, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner) != 0) throw new Exception("allow-stale run failed");
            File.Delete(Path.Combine(root4, "repos", "dirty", "junk.txt"));
            var calls4 = 0;
            int Count4(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls4); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root4, "repos"), out4, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", Count4) != 0) throw new Exception("clean re-run failed");
            if (calls4 != 1) throw new Exception($"clean re-run at same SHA performed {calls4} scans — a staleScan-marked cache was silently reused");
            Console.WriteLine("ok   scan-estate-dirty-tree (skip; allow-stale scans; clean re-run rescans)"); pass++;
            ForceDelete(root4); ForceDelete(out4);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-dirty-tree: {ex.Message}"); }

        // 5. cache key honesty: --exclude changes and tracemap dll changes force rescan
        try
        {
            var root5 = Path.Combine(Path.GetTempPath(), "ua-se5-" + Guid.NewGuid().ToString("N")[..8]);
            var out5 = Path.Combine(Path.GetTempPath(), "ua-se5-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root5);
            EstateRepo(root5, "eps");
            var calls5 = 0;
            int Count5(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls5); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count5) != 0) throw new Exception("run 1 failed");
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count5) != 0) throw new Exception("run 2 failed");
            if (calls5 != 1) throw new Exception("identical run 2 must reuse");
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, null, null, "team-a", false, new[] { "Migrations/**" }, "P", "1", "2", Count5) != 0) throw new Exception("run 3 failed");
            if (calls5 != 2) throw new Exception("changed --exclude must rescan");
            var dllA = Path.Combine(Path.GetTempPath(), "ua-se5-a.dll");
            var dllB = Path.Combine(Path.GetTempPath(), "ua-se5-b.dll");
            File.WriteAllText(dllA, "assembly-A"); File.WriteAllText(dllB, "assembly-B");
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, dllA, null, "team-a", false, new[] { "Migrations/**" }, "P", "1", "2", Count5) != 0) throw new Exception("run 4 failed");
            if (calls5 != 3) throw new Exception("new --tracemap dll (hash) must rescan");
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, dllA, null, "team-a", false, new[] { "Migrations/**" }, "P", "1", "2", Count5) != 0) throw new Exception("run 5 failed");
            if (calls5 != 3) throw new Exception("same dll + same excludes must reuse");
            if (ScanEstate.Run(Path.Combine(root5, "repos"), out5, dllB, null, "team-a", false, new[] { "Migrations/**" }, "P", "1", "2", Count5) != 0) throw new Exception("run 6 failed");
            if (calls5 != 4) throw new Exception("different-bytes dll must rescan");
            Console.WriteLine("ok   scan-estate-cachekey (exclude + tracemap-hash dimensions pinned)"); pass++;
            ForceDelete(root5); ForceDelete(out5); File.Delete(dllA); File.Delete(dllB);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-cachekey: {ex.Message}"); }

        // 6. cache honesty: facts-without-manifest warns+skips; scanner failure keeps the old cache, no residue
        try
        {
            var root6 = Path.Combine(Path.GetTempPath(), "ua-se6-" + Guid.NewGuid().ToString("N")[..8]);
            var out6 = Path.Combine(Path.GetTempPath(), "ua-se6-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root6);
            EstateRepo(root6, "zeta");
            Directory.CreateDirectory(Path.Combine(out6, "scans", "zeta"));
            File.WriteAllText(Path.Combine(out6, "scans", "zeta", "facts.ndjson"), "{}\n"); // facts without manifest
            if (ScanEstate.Run(Path.Combine(root6, "repos"), out6, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 1) throw new Exception("facts-without-manifest single-repo run must exit 1 (0 fresh)");
            using (var m6 = SEManifest(out6))
                if (m6.RootElement.GetProperty("repos")[0].GetProperty("reason").GetString()!.Contains("no scan-manifest.json") != true)
                    throw new Exception("facts-without-manifest reason missing");
            // scanner failure: previous cache intact, no tmp/old residue, repo skipped, then recovers
            Directory.Delete(Path.Combine(out6, "scans", "zeta"), true);
            if (ScanEstate.Run(Path.Combine(root6, "repos"), out6, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0) throw new Exception("seed run failed");
            int Fail6(ScanEstate.ScanRequest r) { Directory.CreateDirectory(r.ScanOutDir); File.WriteAllText(Path.Combine(r.ScanOutDir, "facts.ndjson"), "partial\n"); return 9; }
            // bump so a rescan is needed
            var zeta6 = Path.Combine(root6, "repos", "zeta");
            File.WriteAllText(Path.Combine(zeta6, "b.txt"), "x");
            Push.Git(zeta6, "add -A", out _, out _); Push.Git(zeta6, "-c user.email=ua@test -c user.name=ua commit -qm b", out _, out _); Push.Git(zeta6, "push -q origin main", out _, out _);
            if (ScanEstate.Run(Path.Combine(root6, "repos"), out6, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Fail6) != 1) throw new Exception("single-repo estate with a failed scan must exit 1 (0 fresh) — skip visible in manifest");
            // NOTE (2026-10-23): Fail6 now runs 3 times (bounded backoff retries) and sleeps 5+15s
            // total — the retry armor is the FIX for the moving-victim race, not a regression.
            if (!File.Exists(Path.Combine(out6, "scans", "zeta", "scan-manifest.json"))) throw new Exception("failed scan must leave the previous cache intact");
            if (Directory.GetDirectories(Path.Combine(out6, "scans")).Any(d => Path.GetFileName(d).StartsWith('.'))) throw new Exception("tmp/old residue left behind");
            using (var m6b = SEManifest(out6))
                if (m6b.RootElement.GetProperty("repos")[0].GetProperty("reason").GetString() != "tracemap exited 9 after 3 attempt(s)") throw new Exception("failure reason wrong");
            if (ScanEstate.Run(Path.Combine(root6, "repos"), out6, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0) throw new Exception("recovery run failed");
            using (var m6c = SEManifest(out6))
                if (m6c.RootElement.GetProperty("repos")[0].GetProperty("status").GetString() != "scanned") throw new Exception("recovery must rescan");
            Console.WriteLine("ok   scan-estate-cache-honesty (facts-w/o-manifest; failure keeps cache, no residue)"); pass++;

            // ci-hints sidecar auto-enables the ci producer lane (2026-10-23: the comment always
            // promised flagless pickup; this pins the implementation to it — a lane-off pass is silent otherwise)
            {
                var root7 = Path.Combine(Path.GetTempPath(), "ua-ci-auto-" + Guid.NewGuid().ToString("N")[..8]);
                var out7 = Path.Combine(Path.GetTempPath(), "ua-ci-auto-out-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(root7);
                EstateRepo(root7, "zeta"); // the established shape: origin remote, committed files, trunk resolvable
                Directory.CreateDirectory(out7);
                var hints7 = new System.Text.StringBuilder().Append('{').Append('"').Append("schemaVersion").Append('"').Append(':').Append('"').Append("ci-hints.v1").Append('"').Append(',')
                    .Append('"').Append("packWorkflows").Append('"').Append(":[{").Append('"').Append("uses").Append('"').Append(':').Append('"').Append("org/x/.github/workflows/r.yml").Append('"').Append("}]}\n");
                File.WriteAllText(Path.Combine(out7, "ci-hints.v1.json"), hints7.ToString());
                bool sawLane = false;
                int Capture7(ScanEstate.ScanRequest r) { sawLane = r.IndexCiProducers; return StubScanner(r); }
                if (ScanEstate.Run(Path.Combine(root7, "repos"), out7, null, null, "team-a", false, Array.Empty<string>(), null, null, null, Capture7, indexCiProducers: false) != 0) throw new Exception("auto-enable seed run failed");
                if (!sawLane) throw new Exception("sidecar present but ci lane did NOT auto-enable");
                File.Delete(Path.Combine(out7, "ci-hints.v1.json"));
                sawLane = true;
                if (ScanEstate.Run(Path.Combine(root7, "repos"), out7, null, null, "team-a", false, Array.Empty<string>(), null, null, null, Capture7, indexCiProducers: false, updateCheckouts: false, worktreeMode: false) != 0) throw new Exception("no-sidecar run failed");
                if (sawLane) throw new Exception("no sidecar and no flag — the lane must be OFF (loud note, not silent)");
                Console.WriteLine("ok   scan-estate-ci-auto-enable (sidecar alone enables the ci lane; flag enables; neither = off)"); pass++;
                ForceDelete(root7);
            }
            ForceDelete(root6); ForceDelete(out6);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-cache-honesty: {ex.Message}"); }

        // 7. scope: excluded repo not scanned; report statement; include-mode manifest + report
        try
        {
            var root7 = Path.Combine(Path.GetTempPath(), "ua-se7-" + Guid.NewGuid().ToString("N")[..8]);
            var out7 = Path.Combine(Path.GetTempPath(), "ua-se7-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root7);
            EstateRepo(root7, "alpha");
            EstateRepo(root7, "beta");
            EstateRepo(root7, "gamma");
            var scopeEx = Path.Combine(Path.GetTempPath(), "ua-se7-scope-ex.json");
            File.WriteAllText(scopeEx, "{\"schemaVersion\":\"estate-scope.v0\",\"exclude\":[\"beta\"]}\n");
            var calls7 = 0;
            int Count7(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls7); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root7, "repos"), out7, null, scopeEx, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", Count7) != 0) throw new Exception("scoped run failed");
            if (calls7 != 2) throw new Exception($"excluded beta must not scan ({calls7} calls)");
            if (Directory.Exists(Path.Combine(out7, "scans", "beta"))) throw new Exception("beta scan dir must not exist");
            var rep7 = File.ReadAllText(Path.Combine(out7, "report.md"));
            if (!rep7.Contains("- Scope: 1 repos out of scope by config: beta")) throw new Exception("report scope statement missing");
            if (!File.Exists(Path.Combine(out7, "fixture", "input", "scope.v0.json"))) throw new Exception("scope file not copied into the fixture");
            // Baz r2: the fixture's scope bytes come from the SNAPSHOT of the one validated read —
            // one run can never mix two scope versions, and the snapshot stays as provenance
            var snapshot7 = Path.Combine(out7, "scope.snapshot.json");
            if (!File.Exists(snapshot7)) throw new Exception("scope.snapshot.json missing (the run's actual evidence)");
            if (File.ReadAllText(snapshot7) != File.ReadAllText(Path.Combine(out7, "fixture", "input", "scope.v0.json"))) throw new Exception("fixture scope bytes differ from the snapshot");
            using (var m7 = SEManifest(out7))
                if (m7.RootElement.GetProperty("repos").EnumerateArray().First(e => e.GetProperty("name").GetString() == "beta").GetProperty("status").GetString() != "out-of-scope")
                    throw new Exception("manifest: beta must be out-of-scope");
            // include-mode: only alpha listed; beta+gamma out-of-scope (named in the manifest, counted in the report)
            var out7b = Path.Combine(Path.GetTempPath(), "ua-se7-out2-" + Guid.NewGuid().ToString("N")[..8]);
            var scopeIn = Path.Combine(Path.GetTempPath(), "ua-se7-scope-in.json");
            File.WriteAllText(scopeIn, "{\"schemaVersion\":\"estate-scope.v0\",\"include\":[\"alpha\"]}\n");
            if (ScanEstate.Run(Path.Combine(root7, "repos"), out7b, null, scopeIn, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner) != 0) throw new Exception("include-mode run failed");
            var rep7b = File.ReadAllText(Path.Combine(out7b, "report.md"));
            if (!rep7b.Contains("- Scope: include-mode — 1 repos in scope by config")) throw new Exception("include-mode report line missing");
            using (var m7b = SEManifest(out7b))
            {
                var st7 = m7b.RootElement.GetProperty("repos").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString(), e => e.GetProperty("status").GetString());
                if (st7["alpha"] != "scanned" || st7["beta"] != "out-of-scope" || st7["gamma"] != "out-of-scope") throw new Exception($"include-mode statuses: {string.Join(",", st7.Select(kv => kv.Key + "=" + kv.Value))}");
            }
            Console.WriteLine("ok   scan-estate-scope (exclude + include modes, statement + manifest)"); pass++;
            ForceDelete(root7); ForceDelete(out7); ForceDelete(out7b); File.Delete(scopeEx); File.Delete(scopeIn);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-scope: {ex.Message}"); }

        // 7c. scope as a PLAIN LIST (the onboarding pre-work carrier): one name per line, '#' comments,
        // blank lines, CRLF tolerated; means include-mode; the snapshot + fixture copy stay canonical
        // estate-scope.v0 JSON no matter which form was authored; an effectively-empty list is a typed error
        try
        {
            var root7c = Path.Combine(Path.GetTempPath(), "ua-se7c-" + Guid.NewGuid().ToString("N")[..8]);
            var out7c = Path.Combine(Path.GetTempPath(), "ua-se7c-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root7c);
            EstateRepo(root7c, "alpha");
            EstateRepo(root7c, "beta");
            EstateRepo(root7c, "gamma");
            var listPath = Path.Combine(Path.GetTempPath(), "ua-se7c-list-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            File.WriteAllText(listPath, "# the estate I actually care about\r\nalpha\r\n\r\nbeta\r\n# gamma deliberately left out\r\n");
            if (ScanEstate.Run(Path.Combine(root7c, "repos"), out7c, null, listPath, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0)
                throw new Exception("list-scope run failed");
            using (var m7c = SEManifest(out7c))
            {
                var st7c = m7c.RootElement.GetProperty("repos").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString(), e => e.GetProperty("status").GetString());
                if (st7c["alpha"] != "scanned" || st7c["beta"] != "scanned" || st7c["gamma"] != "out-of-scope") throw new Exception($"list-scope statuses: {string.Join(",", st7c.Select(kv => kv.Key + "=" + kv.Value))}");
            }
            var rep7c = File.ReadAllText(Path.Combine(out7c, "report.md"));
            if (!rep7c.Contains("- Scope: include-mode — 2 repos in scope by config")) throw new Exception("list-scope report statement missing");
            if (rep7c.Contains("out of scope by config: gamma")) throw new Exception("a pure include list has no exclude entries to echo — unlisted repos live in the manifest, not the plan");
            // the fixture copy is canonical JSON (schema'd bytes downstream), and the snapshot equals it
            var fixtureScope7c = File.ReadAllText(Path.Combine(out7c, "fixture", "input", "scope.v0.json"));
            var (parsed7c, parseErr7c) = Scope.ParseAndValidate(fixtureScope7c, "scope.v0.json");
            if (parseErr7c is not null || parsed7c?.EffectiveInclude is not { Count: 2 } || !parsed7c.EffectiveInclude.Contains("alpha") || !parsed7c.EffectiveInclude.Contains("beta"))
                throw new Exception($"fixture scope must be canonical include-JSON for the list: {parseErr7c}");
            if (fixtureScope7c != File.ReadAllText(Path.Combine(out7c, "scope.snapshot.json"))) throw new Exception("scope snapshot differs from the fixture copy");
            // a name with spaces survives verbatim; duplicates collapse with the same warning as JSON; empty = typed error
            var spPath = listPath + ".sp";
            File.WriteAllText(spPath, "repo with spaces\r\nrepo with spaces\r\n");
            var (spCanon, spErr) = Scope.ReadCanonicalText(spPath);
            if (spErr is not null) throw new Exception("space-name list must load");
            var (spScope, spVErr) = Scope.ParseAndValidate(spCanon, "sp.txt");
            if (spVErr is not null || spScope!.EffectiveInclude is not { Count: 1 } || spScope.EffectiveInclude[0] != "repo with spaces") throw new Exception("space-name + duplicate list handling wrong");
            File.WriteAllText(spPath, "# nothing but comments\r\n\r\n");
            var (_, emptyErr) = Scope.ReadCanonicalText(spPath);
            if (emptyErr is null || !emptyErr.Contains("names nothing")) throw new Exception("effectively-empty list must be a typed error");
            var savedErr7c = Console.Error; var cap7c = new System.IO.StringWriter();
            Console.SetError(cap7c);
            var rcEmpty = ScanEstate.Run(Path.Combine(root7c, "repos"), out7c, null, spPath, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner);
            Console.SetError(savedErr7c);
            if (rcEmpty != 1 || !cap7c.ToString().Contains("names nothing")) throw new Exception($"empty list must refuse before scanning (rc {rcEmpty})");
            Console.WriteLine("ok   scan-estate-scope-list (plain-list carrier: comments/CRLF/spaces; canonical-JSON snapshot; empty = typed error)"); pass++;
            ForceDelete(root7c); ForceDelete(out7c); File.Delete(listPath); File.Delete(spPath);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-scope-list: {ex.Message}"); }

        // 7d. absence receipts — the end-of-run summary must join the ownership file against the run
        // manifest so an operator never joins the two lists by hand (live 2026-11-08: one tracemap
        // exit-1 skip surfaced in BOTH the skip tally and the "assigned but absent" warning with no
        // linkage). Pins: run-1 (all evidenced) prints NO absent lines; run-2 exercises all three
        // absence shapes — skipped-with-receipt (the tail rides the line), URL-form ownership key
        // joined by last segment, and a stale entry with no scan-set entry at all. The scanner-retry
        // seam (ScanRetryDelaysMs) makes the skip path real-time; this is also the retry armor's
        // first-ever coverage.
        try
        {
            var savedDelays = ScanEstate.ScanRetryDelaysMs;
            ScanEstate.ScanRetryDelaysMs = Array.Empty<int>();
            var root7d = Path.Combine(Path.GetTempPath(), "ua-se7d-" + Guid.NewGuid().ToString("N")[..8]);
            var out7d = Path.Combine(Path.GetTempPath(), "ua-se7d-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root7d);
            EstateRepo(root7d, "alpha");
            EstateRepo(root7d, "beta");
            EstateRepo(root7d, "gamma");
            var savedErr7d = Console.Error; var cap7d = new System.IO.StringWriter();
            Console.SetError(cap7d);
            var rc7d = ScanEstate.Run(Path.Combine(root7d, "repos"), out7d, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner);
            Console.SetError(savedErr7d);
            if (rc7d != 0) throw new Exception($"run-1 exited {rc7d}");
            if (cap7d.ToString().Contains("absent ")) throw new Exception("run-1: every assigned repo was evidenced — an absent line must not print");
            var own7d = File.ReadAllText(Path.Combine(out7d, "ownership.v0.json"));
            if (!own7d.Contains("\"repo\": \"beta\""))
                throw new Exception("run-1 ownership bootstrap wrong");
            // the human-edit path (assignments sacred — the tool never prunes): alpha gets a URL-form
            // key (last-segment join), ghost-repo is added (stale — not in the repos root at all)
            var ownPath7d = Path.Combine(out7d, "ownership.v0.json");
            var own7dEd = File.ReadAllText(ownPath7d)
                .Replace("\"repo\": \"alpha\"", "\"repo\": \"https://ghe.acme/acme/alpha\"")
                .Replace("\"ownerships\": [", "\"ownerships\": [\n    {\"repo\": \"https://ghe.old/old-org/ghost-repo\", \"team\": \"team-a\"},");
            File.WriteAllText(ownPath7d, own7dEd);
            // beta's HEAD must MOVE so run-2 cannot ride run-1's cache — the skip must come from a
            // REAL scan attempt (the scanner exiting 1), the exact shape the live estate produced
            File.WriteAllText(Path.Combine(root7d, "repos", "beta", "moved.txt"), "moved");
            Push.Git(Path.Combine(root7d, "repos", "beta"), "add -A", out _, out _);
            Push.Git(Path.Combine(root7d, "repos", "beta"), "commit -q -m \"move beta forward\"", out _, out _);
            Push.Git(Path.Combine(root7d, "repos", "beta"), "push -q origin HEAD", out _, out _); // at-trunk rule: a local-only commit reads as behind/ahead-tip and skips before any scan runs
            int SelectiveScanner7d(ScanEstate.ScanRequest r) => r.RepoPath.Replace('\\', '/').EndsWith("/beta", StringComparison.Ordinal) ? 1 : StubScanner(r); // beta dies on attempt 1 (seam: no backoff sleeps)
            var cap7d2 = new System.IO.StringWriter();
            Console.SetError(cap7d2);
            var rc7d2 = ScanEstate.Run(Path.Combine(root7d, "repos"), out7d, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", SelectiveScanner7d);
            Console.SetError(savedErr7d);
            if (rc7d2 != 0) throw new Exception($"run-2 exited {rc7d2}");
            var err7d2 = cap7d2.ToString();
            if (!err7d2.Contains("skip reasons: 1x tracemap exited 1")) throw new Exception("skip tally line missing");
            if (!err7d2.Contains($"  skipped beta — tracemap exited 1 after 1 attempt(s)")) throw new Exception("skip receipt line missing (name + reason must ride the summary)");
            if (!err7d2.Contains("absent beta: SKIPPED this run — tracemap exited 1 after 1 attempt(s) — re-run to recover (assignment kept)"))
                throw new Exception("cause-bearing absence line for the skipped repo missing");
            if (!err7d2.Contains("absent https://ghe.old/old-org/ghost-repo: NOT discovered this run"))
                throw new Exception("stale-entry absence line missing");
            if (err7d2.Contains("absent alpha")) throw new Exception("alpha was evidenced (reused/scanned) — an absent line must not print despite the URL-form key");
            if (!err7d2.Contains("note: 2 ownership-assigned repo(s) had no evidence this run")) throw new Exception("absence count note missing");
            Console.WriteLine("ok   scan-estate-absence-receipts (skip tally + per-repo receipts; absent lines name the cause: skipped/stale; evidenced repos stay silent)"); pass++;
            ScanEstate.ScanRetryDelaysMs = savedDelays;
            ForceDelete(root7d); ForceDelete(out7d);
        }
        catch (Exception ex) { fail++; ScanEstate.ScanRetryDelaysMs = new[] { 5000, 15000 }; Console.WriteLine($"FAIL scan-estate-absence-receipts: {ex.Message}"); }

        // 7e. the safe-pull default (2026-11-08, Joe's ask): a checkout already ON the trunk branch and
        // CLEAN fast-forwards in place instead of churning a satellite worktree every run. Pins: pulled
        // repo scans IN PLACE (ScanMode in-place, pull provenance on the entry, checkout at tip after);
        // a dirty repo declines loudly and takes the satellite; an at-tip repo is never touched; the
        // flag run pulls nothing; and run-2 REUSES the pulled repo's in-place cache on a worktree run
        // (the cross-mode clean-tip rule — without it the pulled repo would rescan forever).
        try
        {
            var root7e = Path.Combine(Path.GetTempPath(), "ua-se7e-" + Guid.NewGuid().ToString("N")[..8]);
            var out7e = Path.Combine(Path.GetTempPath(), "ua-se7e-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root7e);
            EstateRepo(root7e, "alpha");
            EstateRepo(root7e, "beta");
            EstateRepo(root7e, "gamma");
            void MakeBehind(string n, bool dirty)
            {
                var d = Path.Combine(root7e, "repos", n);
                File.WriteAllText(Path.Combine(d, "forward.txt"), "advance " + Guid.NewGuid().ToString("N")); // unique content: the commit must actually happen or the tip never moves and later runs reuse instead of rescan
                Push.Git(d, "add -A", out _, out _);
                Push.Git(d, "commit -q -m \"advance\"", out _, out _);
                Push.Git(d, "push -q origin HEAD", out _, out _);
                Push.Git(d, "reset -q --hard HEAD~1", out _, out _); // behind the trunk by one, clean
                if (dirty) File.WriteAllText(Path.Combine(d, "stray.txt"), "untracked dirt"); // porcelain non-empty
            }
            MakeBehind("alpha", dirty: false);
            MakeBehind("beta", dirty: true);
            var cap7e = new System.IO.StringWriter(); var savedErr7e = Console.Error;
            Console.SetError(cap7e);
            var rc7e = ScanEstate.Run(Path.Combine(root7e, "repos"), out7e, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, worktreeMode: true);
            Console.SetError(savedErr7e);
            if (rc7e != 0) throw new Exception($"run-1 exited {rc7e}");
            var err7e = cap7e.ToString();
            if (!err7e.Contains("pull   alpha: clean on-trunk checkout fast-forwarded to")) throw new Exception("alpha pull line missing");
            if (!err7e.Contains("note   beta: no in-place scan (working tree dirty)")) throw new Exception("beta dirty-decline note missing");
            if (err7e.Contains("pull   gamma")) throw new Exception("gamma is at tip — a pull line must not print");
            if (err7e.Contains("note   gamma")) throw new Exception("gamma is at tip — no satellite note either");
            Push.Git(Path.Combine(root7e, "repos", "alpha"), "rev-parse HEAD", out var alphaHead, out _);
            Push.Git(Path.Combine(root7e, "repos", "alpha"), "rev-parse origin/main", out var alphaTip, out _); // trunk resolution: origin/main first
            if (alphaHead.Trim() != alphaTip.Trim()) throw new Exception($"alpha checkout must sit at tip after the pull ({alphaHead.Trim()} vs {alphaTip.Trim()})");
            var alphaMode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(out7e, "scans", "alpha", "scan-estate.json"))); // parse, never raw-text: the per-repo files are now indented (operator-opened)
            var betaMode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(out7e, "scans", "beta", "scan-estate.json")));
            if (alphaMode?["scanMode"]?.GetValue<string>() != "in-place") throw new Exception($"pulled alpha must scan IN PLACE (satellite churn was the symptom): {alphaMode?["scanMode"]?.GetValue<string>()}");
            if (betaMode?["scanMode"]?.GetValue<string>() != "worktree") throw new Exception("declined beta must scan via satellite");
            using (var m7e = SEManifest(out7e))
            {
                var r7e = m7e.RootElement.GetProperty("repos").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString(), e => (e.GetProperty("status").GetString(), e.TryGetProperty("reason", out var rr) ? rr.GetString() : null));
                if (r7e["alpha"].Item1 != "scanned" || r7e["alpha"].Item2 is null || !r7e["alpha"].Item2.Contains("checkout fast-forwarded to")) throw new Exception("alpha manifest entry must carry pull provenance");
                if (r7e["beta"].Item1 != "scanned") throw new Exception("beta (dirty, satellite) must still scan");
            }
            // run 2: alpha sits at tip now — its in-place cache must REUSE on this worktree run
            var cap7e2 = new System.IO.StringWriter();
            Console.SetError(cap7e2);
            var rc7e2 = ScanEstate.Run(Path.Combine(root7e, "repos"), out7e, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, worktreeMode: true);
            Console.SetError(savedErr7e);
            if (rc7e2 != 0) throw new Exception($"run-2 exited {rc7e2}");
            if (!cap7e2.ToString().Contains("reuse  alpha")) throw new Exception("the pulled repo's in-place cache must reuse on the next worktree run (cross-mode clean-tip rule)");
            // run 3: alpha behind AGAIN, --never-ff-or-pull — nothing pulls, satellite takes it
            MakeBehind("alpha", dirty: false);
            Push.Git(Path.Combine(root7e, "repos", "alpha"), "rev-parse HEAD", out var alphaHeadBefore3, out _);
            var cap7e3 = new System.IO.StringWriter();
            Console.SetError(cap7e3);
            var rc7e3 = ScanEstate.Run(Path.Combine(root7e, "repos"), out7e, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, worktreeMode: true, neverFfOrPull: true);
            Console.SetError(savedErr7e);
            if (rc7e3 != 0) throw new Exception($"run-3 exited {rc7e3}");
            if (cap7e3.ToString().Contains("pull   alpha")) throw new Exception("--never-ff-or-pull must suppress the in-place pull");
            Push.Git(Path.Combine(root7e, "repos", "alpha"), "rev-parse HEAD", out var alphaHead3, out _);
            if (alphaHead3.Trim() != alphaHeadBefore3.Trim()) throw new Exception("the flag run must leave the behind checkout untouched (HEAD must not move)");
            // run 5: --always-worktree — the pull still fires (default posture freshens the checkout)
            // but EVERY scan runs on a frozen satellite: snapshot atomicity on demand (Joe, 2026-11-09)
            MakeBehind("alpha", dirty: false);
            var cap7e5 = new System.IO.StringWriter();
            Console.SetError(cap7e5);
            var rc7e5 = ScanEstate.Run(Path.Combine(root7e, "repos"), out7e, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner, worktreeMode: true, alwaysWorktree: true);
            Console.SetError(savedErr7e);
            if (rc7e5 != 0) throw new Exception($"always-worktree run exited {rc7e5}");
            if (!cap7e5.ToString().Contains("pull   alpha")) throw new Exception("--always-worktree must keep the safe-pull (it only changes where the scan runs)");
            var alphaMode5 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(out7e, "scans", "alpha", "scan-estate.json")));
            if (alphaMode5?["scanMode"]?.GetValue<string>() != "worktree") throw new Exception("--always-worktree must scan every repo on a satellite (alpha was clean and eligible)");
            // the contradictory pair is a typed refusal — at the CLI parse layer (ScanEstate.Run never sees it)
            var exe7e = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var psi7e = new System.Diagnostics.ProcessStartInfo(exe7e) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psi7e.ArgumentList.Add("scan-estate"); psi7e.ArgumentList.Add("--repos-root"); psi7e.ArgumentList.Add(Path.Combine(root7e, "repos"));
            psi7e.ArgumentList.Add("--out"); psi7e.ArgumentList.Add(Path.Combine(Path.GetTempPath(), "ua-se7e-refused-" + Guid.NewGuid().ToString("N")[..8]));
            psi7e.ArgumentList.Add("--update-checkouts"); psi7e.ArgumentList.Add("--never-ff-or-pull");
            string err7e4;
            using (var p = System.Diagnostics.Process.Start(psi7e)!)
            { p.StandardOutput.ReadToEnd(); err7e4 = p.StandardError.ReadToEnd(); p.WaitForExit(30000); }
            if (!err7e4.Contains("contradictory")) throw new Exception("--never-ff-or-pull + --update-checkouts must refuse at the CLI layer");
            Console.WriteLine("ok   scan-estate-safe-pull (clean on-trunk repo scans in place — pulled if behind, silent if at tip; dirty declines to satellite; flag suppresses; --always-worktree keeps pulls but freezes every scan; contradictory pair refuses; pulled cache reuses cross-mode)"); pass++;
            ForceDelete(root7e); ForceDelete(out7e);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-safe-pull: {ex.Message}"); }

        // 8. alternates: two checkouts of one origin -> the later is visibly skipped; no-origin always skipped
        try
        {
            var root8 = Path.Combine(Path.GetTempPath(), "ua-se8-" + Guid.NewGuid().ToString("N")[..8]);
            var out8 = Path.Combine(Path.GetTempPath(), "ua-se8-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root8);
            EstateRepo(root8, "alpha");
            // a second checkout of the SAME origin (clone of the bare)
            Push.Git(root8, $"clone -q \"{root8}/origins/alpha.git\" \"{root8}/repos/alpha-clone\"", out _, out _);
            // a repo with no remote at all
            var noOrigin = Path.Combine(root8, "repos", "theta");
            Directory.CreateDirectory(noOrigin);
            File.WriteAllText(Path.Combine(noOrigin, "README.md"), "x");
            Push.Git(noOrigin, "init -q .", out _, out _);
            Push.Git(noOrigin, "config user.email ua@test", out _, out _);
            Push.Git(noOrigin, "config user.name ua", out _, out _);
            Push.Git(noOrigin, "add -A", out _, out _);
            Push.Git(noOrigin, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(noOrigin, "branch -m main", out _, out _);
            if (ScanEstate.Run(Path.Combine(root8, "repos"), out8, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0) throw new Exception("run failed");
            using (var m8 = SEManifest(out8))
            {
                var st8 = m8.RootElement.GetProperty("repos").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString(), e => (status: e.GetProperty("status").GetString(), reason: e.TryGetProperty("reason", out var rr) ? rr.GetString() : null));
                if (st8["alpha-clone"].status != "skipped" || !st8["alpha-clone"].reason!.Contains("alternate checkout of alpha")) throw new Exception($"alternate skip wrong: {st8["alpha-clone"]}");
                if (st8["theta"].status != "skipped" || st8["theta"].reason != "no git remotes configured") throw new Exception($"no-remote skip wrong (zero remotes is its own reason since the single-remote fallback): {st8["theta"]}");
            }
            if (ScanEstate.Run(Path.Combine(root8, "repos"), out8, null, null, "team-a", true, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0) throw new Exception("allow-stale run failed");
            using (var m8b = SEManifest(out8))
            {
                var th8 = m8b.RootElement.GetProperty("repos").EnumerateArray().First(e => e.GetProperty("name").GetString() == "theta");
                if (th8.GetProperty("status").GetString() != "skipped") throw new Exception("no-origin must be skipped even with --allow-stale (F2 never bypassable)");
            }
            Console.WriteLine("ok   scan-estate-alternates (same-origin dedupe; no-origin never bypassable)"); pass++;
            ForceDelete(root8); ForceDelete(out8);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-alternates: {ex.Message}"); }

        // 9. sidecar preservation: ownership update path; producer derives from a pre-placed delta; delta wins
        try
        {
            var root9 = Path.Combine(Path.GetTempPath(), "ua-se9-" + Guid.NewGuid().ToString("N")[..8]);
            var out9 = Path.Combine(Path.GetTempPath(), "ua-se9-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root9);
            EstateRepo(root9, "alpha");
            EstateRepo(root9, "beta");
            if (ScanEstate.Run(Path.Combine(root9, "repos"), out9, null, null, "team-a", false, Array.Empty<string>(), "Newtonsoft.Json", "12.0.3", "13.0.3", StubScanner) != 0) throw new Exception("first run failed");
            // hand-edit ownership (alpha -> another team) and hand-place a REAL delta; delete producer
            var ownPath9 = Path.Combine(out9, "ownership.v0.json");
            var ownNode9 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ownPath9))!;
            foreach (var e9 in ownNode9["ownerships"]!.AsArray())
                if (e9!["repo"]!.GetValue<string>() == "alpha") e9["team"] = "team-z";
            File.WriteAllText(ownPath9, ownNode9.ToJsonString());
            File.WriteAllText(Path.Combine(out9, "delta.json"),
                "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"real\",\"packageName\":\"Serilog\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"3.0.0\",\"newVersion\":\"3.1.0\"}]}\n");
            File.Delete(Path.Combine(out9, "producer-evidence.v0.json"));
            if (ScanEstate.Run(Path.Combine(root9, "repos"), out9, null, null, "team-a", false, Array.Empty<string>(), null, null, null, StubScanner) != 0) throw new Exception("re-run failed");
            var own9 = File.ReadAllText(ownPath9);
            if (!own9.Contains("\"team\": \"team-z\"") || !own9.Contains("\"team\": \"team-a\"")) throw new Exception("ownership update must preserve the manual assignment");
            var prod9 = File.ReadAllText(Path.Combine(out9, "producer-evidence.v0.json"));
            if (!prod9.Contains("Serilog") || prod9.Contains("Newtonsoft")) throw new Exception("producer template must derive from the existing delta (no flags)");
            var delta9 = File.ReadAllText(Path.Combine(out9, "delta.json"));
            if (!delta9.Contains("Serilog")) throw new Exception("existing delta must win untouched");
            if (ScanEstate.Run(Path.Combine(root9, "repos"), out9, null, null, "team-b", false, Array.Empty<string>(), null, null, null, StubScanner) == 0) throw new Exception("--self mismatch must refuse");
            Console.WriteLine("ok   scan-estate-sidecar-preserve (update sacred; producer from delta; delta wins)"); pass++;
            ForceDelete(root9); ForceDelete(out9);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-sidecar-preserve: {ex.Message}"); }

        // 10. refusals: --tracemap when needed, --self bootstrap, delta trio, empty fresh set, ≠1-change delta
        try
        {
            var root10 = Path.Combine(Path.GetTempPath(), "ua-se10-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root10);
            EstateRepo(root10, "alpha");
            var out10 = Path.Combine(Path.GetTempPath(), "ua-se10-out-" + Guid.NewGuid().ToString("N")[..8]);
            // no --tracemap, no seam, scan needed
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", null) != 1) throw new Exception("missing --tracemap must exit 1");
            // no --self, no existing ownership
            var out10b = Path.Combine(Path.GetTempPath(), "ua-se10-out2-" + Guid.NewGuid().ToString("N")[..8]);
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10b, null, null, null, false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 1) throw new Exception("missing --self must exit 1");
            // no delta file, no trio
            var out10c = Path.Combine(Path.GetTempPath(), "ua-se10-out3-" + Guid.NewGuid().ToString("N")[..8]);
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10c, null, null, "team-a", false, Array.Empty<string>(), "P", null, "2", StubScanner) != 1) throw new Exception("missing --delta-old must exit 1");
            if (File.Exists(Path.Combine(out10c, "ownership.v0.json"))) throw new Exception("bootstrap must not write sidecars on the delta-trio refusal");
            // empty fresh set: everything out of scope -> manifest written, typed error, no sidecars
            var scopeAll = Path.Combine(Path.GetTempPath(), "ua-se10-scope.json");
            File.WriteAllText(scopeAll, "{\"schemaVersion\":\"estate-scope.v0\",\"exclude\":[\"alpha\"]}\n");
            var out10d = Path.Combine(Path.GetTempPath(), "ua-se10-out4-" + Guid.NewGuid().ToString("N")[..8]);
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10d, null, scopeAll, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 1) throw new Exception("empty fresh set must exit 1");
            if (!File.Exists(Path.Combine(out10d, "scan-estate.v1.json"))) throw new Exception("manifest must survive the empty-fresh-set error");
            if (File.Exists(Path.Combine(out10d, "ownership.v0.json"))) throw new Exception("no sidecars on the empty-fresh-set path");
            // pre-placed 2-change delta -> typed refusal at bootstrap; null changes -> typed refusal, never an NRE
            var out10e = Path.Combine(Path.GetTempPath(), "ua-se10-out5-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(out10e);
            File.WriteAllText(Path.Combine(out10e, "delta.json"),
                "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"a\",\"packageName\":\"P\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"1\",\"newVersion\":\"2\"},{\"id\":\"b\",\"packageName\":\"Q\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"1\",\"newVersion\":\"2\"}]}\n");
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10e, null, null, "team-a", false, Array.Empty<string>(), null, null, null, StubScanner) != 1) throw new Exception("2-change delta must exit 1");
            var out10f = Path.Combine(Path.GetTempPath(), "ua-se10-out6-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(out10f);
            File.WriteAllText(Path.Combine(out10f, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":null}\n");
            if (ScanEstate.Run(Path.Combine(root10, "repos"), out10f, null, null, "team-a", false, Array.Empty<string>(), null, null, null, StubScanner) != 1) throw new Exception("null-changes delta must exit 1 (typed), not crash");
            Console.WriteLine("ok   scan-estate-refusals (tracemap/self/trio/empty-set/multi-change)"); pass++;
            ForceDelete(root10);
            foreach (var d in new[] { out10, out10b, out10c, out10d, out10e }) if (Directory.Exists(d)) ForceDelete(d);
            File.Delete(scopeAll);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-refusals: {ex.Message}"); }

        // 11. ingest --scope discovery: excluded child skipped, svc-net48 alternate-blocked, explicit wins,
        //     swap leftovers ignored while dot-named REAL scans stay discoverable (SPEC-011 contract)
        try
        {
            var rich11 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var root11 = Path.Combine(Path.GetTempPath(), "ua-se11-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(rich11, "scans"), root11);
            string DotFact(string repo, string id) =>
                $"{{\"factId\":\"{id}\",\"scanId\":\"s\",\"repo\":\"{repo}\",\"commitSha\":\"c\",\"factType\":\"PackageReferenced\",\"ruleId\":\"project.file.v1\",\"evidenceTier\":\"Tier2Structural\",\"evidence\":{{\"filePath\":\"a.csproj\",\"startLine\":1,\"endLine\":1}},\"properties\":{{\"ecosystem\":\"nuget\",\"manifestKind\":\"packagereference\",\"packageName\":\"Newtonsoft.Json\",\"version\":\"12.0.3\"}}}}\n";
            Directory.CreateDirectory(Path.Combine(root11, ".planted.tmp-1234abcd")); // swap-pattern leftover WITH facts
            File.WriteAllText(Path.Combine(root11, ".planted.tmp-1234abcd", "facts.ndjson"), DotFact("planted", "f-swap"));
            Directory.CreateDirectory(Path.Combine(root11, ".dotscan")); // dot-named REAL scan — SPEC-011 says discover it
            File.WriteAllText(Path.Combine(root11, ".dotscan", "facts.ndjson"), DotFact("dotscan", "f-dot"));
            var scope11 = Path.Combine(Path.GetTempPath(), "ua-se11-scope.json");
            File.WriteAllText(scope11, "{\"schemaVersion\":\"estate-scope.v0\",\"exclude\":[\"svc\"]}\n");
            var out11 = Path.Combine(Path.GetTempPath(), "ua-se11-out-" + Guid.NewGuid().ToString("N")[..8]);
            var rc11 = Ingest.Run(Array.Empty<string>(), out11,
                Path.Combine(rich11, "sidecars", "producer-evidence.v0.json"), Path.Combine(rich11, "sidecars", "ownership.v0.json"),
                Path.Combine(rich11, "sidecars", "delta.json"), root11, scope11);
            if (rc11 != 0) throw new Exception($"scoped ingest exited {rc11}");
            var px11 = JsonDocument.Parse(File.ReadAllText(Path.Combine(out11, "input", "package-evidence.v0.json"))).RootElement;
            var repos11 = px11.GetProperty("scanCoverage").EnumerateArray().Select(c => c.GetProperty("repo").GetString()).ToList();
            if (repos11.Contains("svc")) throw new Exception("svc must be out of scope");
            if (repos11.Contains("svc-net48")) throw new Exception("excluding svc must not let svc-net48 sneak in as the first snapshot");
            if (repos11.Contains("planted")) throw new Exception("swap-pattern leftover (.planted.tmp-1234abcd) must be ignored at discovery");
            if (!repos11.Contains("dotscan")) throw new Exception("dot-named scan WITH facts.ndjson must stay discoverable (SPEC-011 contract)");
            if (!File.Exists(Path.Combine(out11, "input", "scope.v0.json"))) throw new Exception("scope file not copied to input");
            // explicit out-of-scope dir: warns but includes (deliberate act)
            var out11b = Path.Combine(Path.GetTempPath(), "ua-se11-out2-" + Guid.NewGuid().ToString("N")[..8]);
            var rc11b = Ingest.Run(new[] { Path.Combine(root11, "svc") }, out11b,
                Path.Combine(rich11, "sidecars", "producer-evidence.v0.json"), Path.Combine(rich11, "sidecars", "ownership.v0.json"),
                Path.Combine(rich11, "sidecars", "delta.json"), null, scope11);
            if (rc11b != 0) throw new Exception($"explicit out-of-scope ingest exited {rc11b}");
            var repos11b = JsonDocument.Parse(File.ReadAllText(Path.Combine(out11b, "input", "package-evidence.v0.json"))).RootElement
                .GetProperty("scanCoverage").EnumerateArray().Select(c => c.GetProperty("repo").GetString()).ToList();
            if (!repos11b.Contains("svc")) throw new Exception("explicit dir must be included despite scope");
            Console.WriteLine("ok   ingest-scope-discovery (excluded + alternate-blocked + swap-ignored + .dotscan discovered + explicit wins)"); pass++;
            ForceDelete(root11); ForceDelete(out11); ForceDelete(out11b); File.Delete(scope11);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ingest-scope-discovery: {ex.Message}"); }

        // 12. ownership --scope: excluded child skipped (alternate-blocked too); an excluded BROKEN
        //     child (manifest-only) warns, never aborts the run
        try
        {
            var rich12 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var root12 = Path.Combine(Path.GetTempPath(), "ua-se12-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(rich12, "scans"), root12);
            Directory.CreateDirectory(Path.Combine(root12, "brokenx"));
            File.WriteAllText(Path.Combine(root12, "brokenx", "scan-manifest.json"), "{}"); // excluded + not a valid scan
            var scope12 = Path.Combine(Path.GetTempPath(), "ua-se12-scope.json");
            File.WriteAllText(scope12, "{\"schemaVersion\":\"estate-scope.v0\",\"exclude\":[\"svc\",\"brokenx\"]}\n");
            var own12 = Path.Combine(Path.GetTempPath(), "ua-se12-own.json");
            if (Ownership.Init(Array.Empty<string>(), root12, "team-a", "all-self", null, own12, scope12) != 0) throw new Exception("scoped ownership init failed (excluded broken child must not abort)");
            var text12 = File.ReadAllText(own12);
            if (text12.Contains("svc")) throw new Exception("svc must be excluded from ownership");
            if (!text12.Contains("billing")) throw new Exception("billing must remain");
            Console.WriteLine("ok   ownership-scope-discovery (excluded child skipped; excluded broken child tolerates)"); pass++;
            ForceDelete(root12); File.Delete(own12); File.Delete(scope12);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ownership-scope-discovery: {ex.Message}"); }

        // 13. --out byte-equality: plan/report files byte-identical to captured child stdout; bare --out refuses
        try
        {
            var exe13 = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var f9_13 = Path.Combine(fixturesRoot, "F9-multi-lockfile-disagreement");
            foreach (var cmd in new[] { "plan", "report" })
            {
                var outFile13 = Path.Combine(Path.GetTempPath(), $"ua-out13-{cmd}.tmp");
                var psiOut = new System.Diagnostics.ProcessStartInfo(exe13) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
                psiOut.ArgumentList.Add(cmd); psiOut.ArgumentList.Add(f9_13); psiOut.ArgumentList.Add("--out"); psiOut.ArgumentList.Add(outFile13);
                psiOut.StandardOutputEncoding = System.Text.Encoding.UTF8;
                using var pOut = System.Diagnostics.Process.Start(psiOut)!;
                var stdoutOut = pOut.StandardOutput.ReadToEnd();
                pOut.StandardError.ReadToEnd(); pOut.WaitForExit(30000);
                if (pOut.ExitCode != 0) throw new Exception($"{cmd} --out exited {pOut.ExitCode}");
                if (stdoutOut.Length != 0) throw new Exception($"{cmd} --out must print nothing to stdout");

                var psiCap = new System.Diagnostics.ProcessStartInfo(exe13) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
                psiCap.ArgumentList.Add(cmd); psiCap.ArgumentList.Add(f9_13);
                psiCap.StandardOutputEncoding = System.Text.Encoding.UTF8;
                using var pCap = System.Diagnostics.Process.Start(psiCap)!;
                var stdoutCap = pCap.StandardOutput.ReadToEnd();
                pCap.StandardError.ReadToEnd(); pCap.WaitForExit(30000);
                if (pCap.ExitCode != 0) throw new Exception($"{cmd} capture exited {pCap.ExitCode}");

                var fileBytes = File.ReadAllBytes(outFile13);
                var stdoutBytes = new System.Text.UTF8Encoding(false).GetBytes(stdoutCap);
                if (!fileBytes.SequenceEqual(stdoutBytes)) throw new Exception($"{cmd}: --out file differs from redirected stdout bytes");
                if (fileBytes.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })) throw new Exception($"{cmd}: --out file has a BOM");
                File.Delete(outFile13);
            }
            // bare trailing --out refuses (never a silent stdout fallback)
            if (Main(new[] { "plan", f9_13, "--out" }) != 1) throw new Exception("bare --out must exit 1");
            if (Main(new[] { "report", f9_13, "-o" }) != 1) throw new Exception("bare -o must exit 1");
            Console.WriteLine("ok   plan-report-out-byte-equality (file == redirected stdout, no BOM; bare --out refuses)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL plan-report-out-byte-equality: {ex.Message}"); }

        // 14. scope plan statement: include-mode echo + one shared validator across surfaces
        try
        {
            var src14 = Path.Combine(fixturesRoot, "F-scope");
            var inc14 = Path.Combine(Path.GetTempPath(), "ua-scope-inc-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(inc14, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(src14, "input"))) File.Copy(f, Path.Combine(inc14, "input", Path.GetFileName(f)));
            File.WriteAllText(Path.Combine(inc14, "input", "scope.v0.json"), "{\"schemaVersion\":\"estate-scope.v0\",\"include\":[\"R4\",\"R3\",\"R3\"],\"exclude\":[\"zz-last\",\"aa-first\"]}\n");
            var plan14 = LoadEngine(inc14).BuildPlan();
            if (plan14.Scope is null || plan14.Scope.Mode != "include") throw new Exception("include mode missing");
            if (plan14.Scope.IncludedCount != 2) throw new Exception($"includedCount must be the deduped config count (R3 twice), got {plan14.Scope.IncludedCount}");
            if (plan14.Scope.OutOfScope is not { Count: 2 } || plan14.Scope.OutOfScope[0] != "aa-first" || plan14.Scope.OutOfScope[1] != "zz-last")
                throw new Exception("outOfScope must be deduped + ordinal, never config order");
            if (!Report.Render(plan14).Contains("- Scope: include-mode — 2 repos in scope by config, 2 out of scope by config: aa-first, zz-last"))
                throw new Exception("include-mode report line wrong");
            // shared validator: same malformed file, same message at ingest-time and plan-load
            // (named scope.v0.json so both surfaces display the same name)
            var badText = "{\"schemaVersion\":\"estate-scope.no\",\"exclude\":[\"x\"]}";
            var bad14 = Path.Combine(Path.GetTempPath(), "ua-scope-bad-" + Guid.NewGuid().ToString("N")[..8], "scope.v0.json");
            Directory.CreateDirectory(Path.GetDirectoryName(bad14)!);
            File.WriteAllText(bad14, badText);
            var savedErr14 = Console.Error;
            var cap14 = new System.IO.StringWriter();
            Console.SetError(cap14);
            var rcBad = Ingest.Run(new[] { Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "scans", "svc") },
                Path.Combine(Path.GetTempPath(), "ua-scope-bad-out-" + Guid.NewGuid().ToString("N")[..8]), null, null, null, null, bad14);
            Console.SetError(savedErr14);
            if (rcBad != 5) throw new Exception($"ingest --scope malformed must exit 5, got {rcBad}");
            string? loadMsg14 = null;
            try
            {
                File.WriteAllText(Path.Combine(inc14, "input", "scope.v0.json"), badText);
                LoadEngine(inc14).BuildPlan();
            }
            catch (UaException ex14) { loadMsg14 = ex14.Message; }
            var ingestMsg14 = cap14.ToString().Split('\n').First(l => l.StartsWith("error: ")).TrimEnd('\r'); // StringWriter WriteLine ends \r\n on Windows (Environment.NewLine)
            if (loadMsg14 is null || ingestMsg14 != "error: " + loadMsg14) throw new Exception($"shared-validator drift: ingest '{ingestMsg14}' vs load '{loadMsg14}'");
            // config contradictions
            var (_, e1) = Scope.ParseAndValidate("{\"schemaVersion\":\"estate-scope.v0\",\"include\":[\"a\"],\"exclude\":[\"a\"]}", "s.json");
            if (e1 is null || !e1.Contains("both include and exclude")) throw new Exception("include∩exclude must be a typed error");
            var (_, e2) = Scope.ParseAndValidate("{\"schemaVersion\":\"estate-scope.v0\",\"include\":[],\"exclude\":[\"x\"]}", "s.json");
            if (e2 is null || !e2.Contains("names nothing")) throw new Exception("include:[] + exclude must be a typed error");
            var (noop, e3) = Scope.ParseAndValidate("{\"schemaVersion\":\"estate-scope.v0\"}", "s.json");
            if (e3 is not null || noop is not null) throw new Exception("validates-to-nothing scope must behave as absent");
            Console.WriteLine("ok   scope-plan-statement (include echo; one validator across surfaces; config errors)"); pass++;
            Directory.Delete(inc14, true); Directory.Delete(Path.GetDirectoryName(bad14)!, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scope-plan-statement: {ex.Message}"); }

        // estate-first flow: ingest WITHOUT a delta builds the fixture (note, not an error);
        // registry/drift-style engine views work; BuildPlan refuses with a pointer to the README
        try
        {
            var outNd = Path.Combine(Path.GetTempPath(), "ua-no-delta-out-" + Guid.NewGuid().ToString("N")[..8]);
            var sideNd = Path.Combine(Path.GetTempPath(), "ua-no-delta-side-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sideNd);
            File.WriteAllText(Path.Combine(sideNd, "producer.json"), "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[]}");
            File.WriteAllText(Path.Combine(sideNd, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"svc\",\"team\":\"team-a\"}]}");
            var errNdPrev = Console.Error;
            var capNd = new System.IO.StringWriter();
            int rcNd;
            try { Console.SetError(capNd); rcNd = Ingest.Run(new[] { Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "scans", "svc") }, outNd, Path.Combine(sideNd, "producer.json"), Path.Combine(sideNd, "ownership.json"), null); }
            finally { Console.SetError(errNdPrev); }
            if (rcNd != 0) throw new Exception($"delta-less ingest must succeed, got exit {rcNd}");
            if (File.Exists(Path.Combine(outNd, "input", "delta.json"))) throw new Exception("no delta was given — none may be invented");
            if (!capNd.ToString().Contains("no delta found") || !capNd.ToString().Contains("registry/drift/audit are unaffected")) throw new Exception("the delta-less note must say what works and what doesn't: " + capNd.ToString());
            var engNd = LoadEngine(outNd); // loads without throwing — the estate views don't need a delta
            if (engNd.HasDelta) throw new Exception("HasDelta must be false for a delta-less fixture");
            if (Registry.Run(outNd).Item2 != 0) throw new Exception("registry must work on a delta-less fixture");
            string? planErrNd = null;
            try { engNd.BuildPlan(); }
            catch (UaException exNd) { planErrNd = exNd.Message; }
            if (planErrNd is null || !planErrNd.Contains("no delta in this fixture") || !planErrNd.Contains("Where the delta comes from") || !planErrNd.Contains("emit-deltas"))
                throw new Exception($"BuildPlan's refusal must teach the three ways to get a delta: {planErrNd}");
            Console.WriteLine("ok   delta-optional (ingest note; registry works; plan refuses with instructions)"); pass++;
            ForceDelete(outNd); ForceDelete(sideNd);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL delta-optional: {ex.Message}"); }

        // 15. PR #2 Baz round 1: empty origin URL never becomes the dedupe key; ALL --delta-* flags
        //     warn (not just --delta-package); persisted failure reasons scrub URL userinfo
        try
        {
            // empty origin URL: F2 passes (origin listed), the URL lookup yields "" -> visible skip, never "" dedupe
            var root15 = Path.Combine(Path.GetTempPath(), "ua-se15-" + Guid.NewGuid().ToString("N")[..8]);
            var out15 = Path.Combine(Path.GetTempPath(), "ua-se15-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(root15, "repos"));
            var e1_15 = EstateRepo(root15, "alpha");
            EstateRepo(root15, "beta");
            Push.Git(e1_15, "remote set-url origin \"\"", out _, out _); // origin exists, URL empty
            var rc15 = ScanEstate.Run(Path.Combine(root15, "repos"), out15, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner);
            if (rc15 != 0) throw new Exception($"beta is fresh — run must succeed despite alpha's broken origin URL (exit {rc15})");
            using (var m15 = SEManifest(out15))
            {
                var a15 = m15.RootElement.GetProperty("repos").EnumerateArray().First(e => e.GetProperty("name").GetString() == "alpha");
                if (a15.GetProperty("status").GetString() != "skipped" || !a15.GetProperty("reason").GetString()!.Contains("no usable URL"))
                    throw new Exception($"empty-origin skip wrong: {a15.GetRawText()}");
                if (!m15.RootElement.GetProperty("repos").EnumerateArray().Any(e => e.GetProperty("name").GetString() == "beta" && e.GetProperty("status").GetString() == "scanned"))
                    throw new Exception("beta must scan normally");
            }

            // all three --delta-* flags warn when an existing delta wins (none silently dropped);
            // --delta-package matches the existing target so the mismatch refusal stays out of the way
            var out15b = Path.Combine(Path.GetTempPath(), "ua-se15-out2-" + Guid.NewGuid().ToString("N")[..8]);
            if (ScanEstate.Run(Path.Combine(root15, "repos"), out15b, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner) != 0)
                throw new Exception("seed run failed");
            Push.Git(e1_15, "remote set-url origin \"" + Path.Combine(root15, "origins", "alpha.git") + "\"", out _, out _); // restore alpha's URL
            var savedErr15 = Console.Error;
            var cap15 = new System.IO.StringWriter();
            Console.SetError(cap15);
            var rc15b = ScanEstate.Run(Path.Combine(root15, "repos"), out15b, null, null, "team-a", false, Array.Empty<string>(), "P", "9.9.9", "9.9.9", StubScanner);
            Console.SetError(savedErr15);
            if (rc15b != 0) throw new Exception($"re-run exited {rc15b}");
            var warn15 = cap15.ToString();
            if (!warn15.Contains("existing delta.json wins (--delta-package --delta-old --delta-new ignored)"))
                throw new Exception($"all-flags delta warning missing or incomplete: {string.Join(" | ", warn15.Split('\n').Where(l => l.Contains("delta.json wins")))}");

            // TrimReason scrubs credential-bearing userinfo before it can reach the manifest
            var scrubbed15 = ScanEstate.TrimReason("fatal: unable to access 'https://user:s3cr3t-token@git.corp.example.com/org/repo.git/': failed connect");
            if (scrubbed15.Contains("s3cr3t-token") || scrubbed15.Contains("user:") || !scrubbed15.Contains("***@git.corp.example.com"))
                throw new Exception($"userinfo not scrubbed: {scrubbed15}");
            var scp15 = ScanEstate.TrimReason("fatal: user:pat@git.internal: repo not found");
            if (scp15.Contains("pat") || !scp15.Contains("***@")) throw new Exception($"scheme-less userinfo not scrubbed: {scp15}");
            // Codex P1: USERNAME-ONLY userinfo (PAT-as-username, no colon) must scrub too
            var pat15 = ScanEstate.TrimReason("fatal: unable to access 'https://ghp_Pr0vIdEnCe123@git.example.com/org/repo.git/': auth failed");
            if (pat15.Contains("ghp_") || !pat15.Contains("***@git.example.com")) throw new Exception($"username-only PAT not scrubbed: {pat15}");
            // Codex r3 P1 + r4/Baz r4: scp-style SINGLE-LABEL hosts (alias@git:org/repo — no dot) must
            // scrub, the host ITSELF masks (internal alias names never reach manifest or sanitized
            // stderr), and underscore aliases (my_ghe:) are recognized like Redact.cs recognizes them
            var scpSingle15 = ScanEstate.TrimReason("secret-token@git:org/repo.git: Permission denied (publickey)");
            if (scpSingle15.Contains("secret-token") || scpSingle15.Contains("@git:") || !scpSingle15.Contains("***@***:")) throw new Exception($"single-label scp host not fully scrubbed: {scpSingle15}");
            var scpSingleB15 = ScanEstate.TrimReason("fatal: 's3cr3t-alias@ghe: Could not read from remote repository'");
            if (scpSingleB15.Contains("s3cr3t-alias") || scpSingleB15.Contains("ghe") || !scpSingleB15.Contains("***@***:")) throw new Exception($"single-label alias host not fully scrubbed: {scpSingleB15}");
            var scpUnder15 = ScanEstate.TrimReason("secret-token@my_ghe:org/repo.git: Permission denied");
            if (scpUnder15.Contains("secret-token") || scpUnder15.Contains("my_ghe") || !scpUnder15.Contains("***@***:")) throw new Exception($"underscore alias not fully scrubbed: {scpUnder15}");
            var dotted15 = ScanEstate.TrimReason("fatal: 'user:pat@git.internal: Could not read'");
            if (!dotted15.Contains("***@git.internal:")) throw new Exception($"dotted host must survive (diagnostic value): {dotted15}");
            // Codex r5: scheme-form URLs with dotless hosts mask too (path/end terminators, not just scp ':')
            var schemeDotless15 = ScanEstate.TrimReason("fatal: unable to access 'ssh://token@ghe/org/repo.git/': auth failed");
            if (schemeDotless15.Contains("token") || schemeDotless15.Contains("@ghe") || !schemeDotless15.Contains("***@***/")) throw new Exception($"scheme-form dotless host not fully masked: {schemeDotless15}");
            var httpsDotless15 = ScanEstate.TrimReason("fatal: unable to access 'https://PAT@intranet/org/repo.git/': denied");
            if (httpsDotless15.Contains("PAT") || httpsDotless15.Contains("@intranet") || !httpsDotless15.Contains("***@***/")) throw new Exception($"https dotless host not fully masked: {httpsDotless15}");
            // Codex P2: IsSwapDir tests BOTH markers independently (embedded .tmp- in a repo name
            // must not mask a real .old-<hex8> suffix)
            if (!Ingest.IsSwapDir(".foo.tmp-copy.old-deadbeef")) throw new Exception("embedded .tmp- masked the .old- marker");
            if (!Ingest.IsSwapDir(".name.tmp-1234abcd")) throw new Exception("plain tmp leftover missed");
            if (!Ingest.IsSwapDir(".weird.old-copy.tmp-00001111")) throw new Exception("embedded .old- masked the .tmp- marker");
            if (Ingest.IsSwapDir(".dotscan") || Ingest.IsSwapDir("normal") || Ingest.IsSwapDir(".x.tmp-nothex!") || Ingest.IsSwapDir(".x.tmp-1234abc")) throw new Exception("IsSwapDir over-matches");
            // Baz r2: cache metadata that is foreign (wrong schemaVersion) or null-exclude must
            // invalidate (rescan), never crash — exercised via the seam
            var metaDir15 = Path.Combine(out15b, "scans", "alpha");
            File.WriteAllText(Path.Combine(metaDir15, "scan-estate.json"), "{\"schemaVersion\":\"scan-estate-cache.v9\",\"exclude\":null}");
            var calls15 = 0;
            int Count15(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls15); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root15, "repos"), out15b, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count15) != 0) throw new Exception("foreign-metadata run failed");
            if (calls15 != 1) throw new Exception($"invalid metadata must force exactly alpha's rescan (beta reused), got {calls15}");
            File.WriteAllText(Path.Combine(metaDir15, "scan-estate.json"), "{\"schemaVersion\":\"scan-estate-cache.v1\",\"exclude\":null}");
            calls15 = 0;
            if (ScanEstate.Run(Path.Combine(root15, "repos"), out15b, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count15) != 0) throw new Exception("null-exclude run failed");
            if (calls15 != 1) throw new Exception($"null-exclude metadata must invalidate (rescan alpha only), got {calls15}");
            // Baz r2: symlinked children are visible skips (exercised where the platform allows creation)
            DirectoryInfo? link15 = null;
            try { link15 = (DirectoryInfo?)Directory.CreateSymbolicLink(Path.Combine(root15, "repos", "linky"), Path.Combine(root15, "repos", "beta")); }
            catch (IOException) { /* Windows without dev mode: creation unavailable — guard is platform-neutral */ }
            catch (UnauthorizedAccessException) { }
            if (link15 is not null)
            {
                calls15 = 0;
                if (ScanEstate.Run(Path.Combine(root15, "repos"), out15b, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count15) != 0) throw new Exception("symlink run failed");
                if (calls15 != 0) throw new Exception("symlinked child must not be scanned (alpha/beta reused)");
                using (var m15s = SEManifest(out15b))
                    if (!m15s.RootElement.GetProperty("repos").EnumerateArray().Any(e => e.GetProperty("name").GetString() == "linky" && e.GetProperty("status").GetString() == "skipped" && e.GetProperty("reason").GetString()!.Contains("symlinked")))
                        throw new Exception("symlink skip not recorded in the manifest");
            }
            Console.WriteLine("ok   scan-estate-baz-round1 (+r2: PAT scrub, both swap markers, metadata invalidation, symlink skip)"); pass++;
            ForceDelete(root15); ForceDelete(out15); ForceDelete(out15b);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL scan-estate-baz-round1: {ex.Message}"); }

        // SPEC-018: ua drift — feed truth, inventory, classification, canonical output, delta candidates
        try
        {
            var fd = Path.Combine(fixturesRoot, "F-drift");
            var feedFd = Path.Combine(fd, "input", "feed-versions.v1.json");
            // golden + determinism + emitted deltas (acceptance 6/7/8)
            var (rep1, canon1, rc1) = Drift.Run(fd, feedFd, null, null);
            if (rc1 != 0 || canon1 is null) throw new Exception($"drift exited {rc1}");
            if (canon1 != File.ReadAllText(Path.Combine(fd, "golden", "drift.v1.json"))) throw new Exception("drift.v1 differs from golden");
            var (rep2, canon2, rc2) = Drift.Run(fd, feedFd, null, null);
            if (rc2 != 0 || canon2 != canon1) throw new Exception("drift not deterministic");
            var emit18 = Path.Combine(Path.GetTempPath(), "ua-dr18-" + Guid.NewGuid().ToString("N")[..8]);
            if (Drift.Run(fd, feedFd, null, emit18).Item3 != 0) throw new Exception("emit run failed");
            var goldenDeltas = Path.Combine(fd, "golden", "deltas");
            var emitted = Directory.GetFiles(emit18).OrderBy(f => f, StringComparer.Ordinal).Select(Path.GetFileName).ToArray();
            var wanted = Directory.GetFiles(goldenDeltas).OrderBy(f => f, StringComparer.Ordinal).Select(Path.GetFileName).ToArray();
            if (!emitted.SequenceEqual(wanted) || emitted.Length != 1) throw new Exception($"emitted {emitted.Length} candidates, expected exactly the golden set");
            foreach (var f in emitted)
                if (File.ReadAllText(Path.Combine(emit18, f)) != File.ReadAllText(Path.Combine(goldenDeltas, f))) throw new Exception($"emitted {f} differs from golden");
            // summary table pinned by the spec (verified against the committed scans). cleanrepo's Serilog site
            // moved from current to unclassified with declaration eligibility: its extractor (project-file/0.2.0)
            // does not state the operation and no resolved row corroborates it (graph contract §21)
            var doc18 = JsonDocument.Parse(canon1).RootElement;
            var sum18 = doc18.GetProperty("summary");
            if (sum18.GetProperty("packagesObserved").GetInt32() != 4 || sum18.GetProperty("behind").GetInt32() != 1
                || sum18.GetProperty("current").GetInt32() != 1 || sum18.GetProperty("ahead").GetInt32() != 1
                || sum18.GetProperty("unclassified").GetInt32() != 5 || sum18.GetProperty("unknownFeedPackages").GetInt32() != 1)
                throw new Exception("summary table drifted: " + sum18.GetRawText());
            var serilog18 = doc18.GetProperty("packages").EnumerateArray().First(p => p.GetProperty("packageId").GetString() == "Serilog")
                .GetProperty("installations").EnumerateArray().ToList();
            var unq18 = serilog18.Single(i => i.GetProperty("evidence").GetString() == Eligibility.UnqualifiedPinEvidence);
            if (unq18.GetProperty("repo").GetString() != "cleanrepo" || unq18.GetProperty("status").GetString() != "unclassified"
                || unq18.GetProperty("reason").GetString() != Eligibility.UnqualifiedPinReason) throw new Exception("cleanrepo unqualified declaration row wrong");
            if (serilog18.Any(i => i.GetProperty("repo").GetString() == "cleanrepo" && i.GetProperty("status").GetString() != "unclassified"))
                throw new Exception("a declared pin the scan could not qualify must never be compared with the feed");
            Directory.Delete(emit18, true);
            Console.WriteLine("ok   drift-golden (F-drift bytes + deltas + determinism + pinned summary)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL drift-golden: {ex.Message}"); }

        // folder feeds: conversion shapes, unresolvable skip, two-versions refusal, missing dir (acceptance 1)
        try
        {
            var ff = Path.Combine(Path.GetTempPath(), "ua-dr-ff-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(ff);
            foreach (var n in new[] { "Newtonsoft.Json.13.0.3.nupkg", "X.13.0.3-beta.1.nupkg", "Foo-Bar.1.0.0.nupkg", "Foo.1.2.0.0.nupkg", "notaversion.nupkg" })
                File.WriteAllText(Path.Combine(ff, n), "empty");
            var fd19 = Path.Combine(fixturesRoot, "F-drift");
            var (_, canon19, rc19) = Drift.Run(fd19, null, ff, null);
            if (rc19 != 0 || canon19 is null) throw new Exception($"folder-feed drift exited {rc19}");
            var doc19 = JsonDocument.Parse(canon19).RootElement;
            var feed19 = doc19.GetProperty("feed");
            if (feed19.GetProperty("source").GetString() != "folder-feed" || feed19.GetProperty("packageCount").GetInt32() != 4)
                throw new Exception($"folder conversion wrong: {feed19.GetRawText()}");
            if (feed19.TryGetProperty("asOf", out _)) throw new Exception("folder feed must not carry asOf");
            // the folder's own truth classifies the estate: Newtonsoft latest 13.0.3 → no longer unclassified
            var nj19 = doc19.GetProperty("packages").EnumerateArray().First(p => p.GetProperty("packageId").GetString() == "Newtonsoft.Json");
            if (!nj19.GetProperty("installations").EnumerateArray().All(i => new[] { "current", "behind" }.Contains(i.GetProperty("status").GetString())))
                throw new Exception("folder-derived latest must classify numeric Newtonsoft rows");
            if (Drift.Run(fd19, null, ff + "-absent", null).Item3 != 1) throw new Exception("missing folder-feed dir must exit 1");
            var beforeCount19 = JsonDocument.Parse(Drift.Run(fd19, null, ff, null).Item2!).RootElement.GetProperty("feed").GetProperty("packageCount").GetInt32();
            File.WriteAllText(Path.Combine(ff, "newtonsoft.json.13.0.3.nupkg"), "empty"); // case-variant SAME version -> collapses
            if (Drift.Run(fd19, null, ff, null).Item3 != 0
                || JsonDocument.Parse(Drift.Run(fd19, null, ff, null).Item2!).RootElement.GetProperty("feed").GetProperty("packageCount").GetInt32() != beforeCount19)
                throw new Exception("case-variant same-version folder files must collapse (not refuse, not double-count)");
            File.WriteAllText(Path.Combine(ff, "Foo.1.2.0.nupkg"), "empty"); // second version of Foo
            if (Drift.Run(fd19, null, ff, null).Item3 != 5) throw new Exception("one id at two versions in a folder must exit 5");
            // parse-shape unit pins (greedy-longest, prerelease-with-dots, hyphen ids, numeric-ending ids)
            if (Drift.ParseNupkgName("Newtonsoft.Json.13.0.3") != ("Newtonsoft.Json", "13.0.3")) throw new Exception("dotted id parse wrong");
            if (Drift.ParseNupkgName("X.13.0.3-beta.1") != ("X", "13.0.3-beta.1")) throw new Exception("prerelease-with-dots parse wrong");
            if (Drift.ParseNupkgName("Foo-Bar.1.0.0") != ("Foo-Bar", "1.0.0")) throw new Exception("hyphenated id parse wrong");
            if (Drift.ParseNupkgName("Foo.1.2.0.0") != ("Foo", "1.2.0.0")) throw new Exception("numeric-ending id must resolve longest-version");
            if (Drift.ParseNupkgName("notaversion").Item1 is not null) throw new Exception("unresolvable must be null");
            Console.WriteLine("ok   drift-folder-feed (shapes, skip, two-versions exit 5, missing dir)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL drift-folder-feed: {ex.Message}"); }

        // feed validation + casing + parity + CLI contract (acceptance 2/3/4/5)
        try
        {
            var fd20 = Path.Combine(fixturesRoot, "F-drift");
            string FeedPath(string name, string content)
            {
                var p = Path.Combine(Path.GetTempPath(), "ua-dr20-" + Guid.NewGuid().ToString("N")[..8], name);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, content);
                return p;
            }
            if (Drift.Run(fd20, FeedPath("f1.json", "{\"schemaVersion\":\"feed-versions.v0\",\"packages\":[]}"), null, null).Item3 != 5) throw new Exception("schemaVersion mismatch must exit 5");
            if (Drift.Run(fd20, FeedPath("f2.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"weird\",\"packages\":[]}"), null, null).Item3 != 5) throw new Exception("bad source must exit 5");
            if (Drift.Run(fd20, FeedPath("f2n1.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":null}"), null, null).Item3 != 5) throw new Exception("packages:null must exit 5 (typed), not crash");
            if (Drift.Run(fd20, FeedPath("f2n2.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[null]}"), null, null).Item3 != 5) throw new Exception("null packages[] element must exit 5 (typed), not crash");
            if (Drift.Run(fd20, FeedPath("f2n3.json", "{\"schemaVersion\":null,\"source\":null,\"packages\":[]}"), null, null).Item3 != 5) throw new Exception("null schemaVersion/source must exit 5 (typed), not crash");
            if (Drift.Run(fd20, FeedPath("f2n4.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"X\",\"version\":\"1.0.0\"},{\"packageId\":\"x\",\"version\":\"2.0.0\"}]}"), null, null).Item3 != 5) throw new Exception("case-variant id at two versions must exit 5");
            if (Drift.Run(fd20, FeedPath("f3.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"Serilog\",\"version\":\"3.1.1\"},{\"packageId\":\"serilog\",\"version\":\"4.0.0\"}]}"), null, null).Item3 != 5) throw new Exception("same id two versions must exit 5");
            var dupPath = FeedPath("f4.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"Serilog\",\"version\":\"3.1.1\"},{\"packageId\":\"Serilog\",\"version\":\"3.1.1\"}]}");
            var (_, dupCanon, dupRc) = Drift.Run(fd20, dupPath, null, null);
            if (dupRc != 0 || JsonDocument.Parse(dupCanon!).RootElement.GetProperty("feed").GetProperty("packageCount").GetInt32() != 1)
                throw new Exception("identical duplicates must collapse to packageCount 1");
            if (Drift.Run(fd20, fd20 + "-absent.json", null, null).Item3 != 1) throw new Exception("missing feed file must exit 1");
            if (Drift.Run(fd20, dupPath, dupPath, null).Item3 != 1) throw new Exception("both truth sources must exit 1");
            if (Drift.Run(fd20, null, null, null).Item3 != 1) throw new Exception("no truth source must exit 1");

            // casing: lowercased shipping lockfile rows + lowercased feed → ONE Newtonsoft entry, estate spelling
            var scratch20 = Path.Combine(Path.GetTempPath(), "ua-dr20x-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fd20, scratch20);
            var lockPath20 = Path.Combine(scratch20, "input", "lockfile-rows.v2.json");
            var lockNode20 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(lockPath20))!;
            foreach (var rep20 in lockNode20["repos"]!.AsArray())
                if (rep20!["repo"]!.GetValue<string>() == "shipping")
                    foreach (var row20 in rep20["rows"]!.AsArray())
                        if (row20!["packageId"]!.GetValue<string>() == "Newtonsoft.Json") row20["packageId"] = "newtonsoft.json";
            File.WriteAllText(lockPath20, lockNode20.ToJsonString());
            var lowerFeed = FeedPath("f5.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"newtonsoft.json\",\"version\":\"13.0.3\"}]}");
            var (_, canonCasing, rcCasing) = Drift.Run(scratch20, lowerFeed, null, null);
            if (rcCasing != 0) throw new Exception($"casing run exited {rcCasing}");
            var pkgs20 = JsonDocument.Parse(canonCasing!).RootElement.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("packageId").GetString()).ToList();
            if (pkgs20.Count(p => p.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)) != 1 || !pkgs20.Contains("Newtonsoft.Json"))
                throw new Exception($"case-variant rows must merge to ONE entry with the estate spelling: {string.Join(",", pkgs20)}");

            // classification parity, structural: the shapes apply also judges (CompareCore rows)
            (string, string, string)[] shapes =
            {
                ("13.0.3", "13.0.3.0", "current"), ("13", "13.0.0.0", "current"), ("12.0.3", "13.0.3", "behind"),
                ("14.0.0", "13.0.3", "ahead"), ("13.0.3-beta", "13.0.3", "unclassified"), ("13.0.3", "13.0.3-beta.1", "unclassified"),
                ("1.0.*", "2.0.0", "unclassified"), ("01.2", "2.0.0", "behind"), // CompareCore parses "01"->1 (its guard rejects only zero-valued pads) — parity means agreeing with it
            };
            foreach (var (installed, latest, want) in shapes)
            {
                var cmp = Apply.CompareCore(installed, latest);
                var got = cmp switch { < 0 => "behind", 0 => "current", > 0 => "ahead", _ => "unclassified" };
                if (got != want) throw new Exception($"parity shape {installed} vs {latest}: {got}, expected {want}");
            }
            if (Drift.Run(fd20, FeedPath("f6.json", "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"Contoso.Core\",\"version\":\"13.0.3-beta\"}]}"), null, null).Item1!
                    .Packages.First(p => p.PackageId == "Contoso.Core").Installations.All(i => i.Status != "unclassified" || i.Reason is null))
                throw new Exception("unclassified rows must carry a D-template reason");
            Directory.Delete(scratch20, true);
            Console.WriteLine("ok   drift-feed-validation (exits 5/1; collapse; casing merge; CompareCore parity)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL drift-feed-validation: {ex.Message}"); }

        // CLI contract: --out byte-equality + sanitized identity + bare flag + delta-precondition refusals (acceptance 5/7)
        try
        {
            var exe21 = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var fd21 = Path.Combine(fixturesRoot, "F-drift");
            var feed21 = Path.Combine(fd21, "input", "feed-versions.v1.json");
            var out21 = Path.Combine(Path.GetTempPath(), "ua-dr21.tmp");
            var psiOut = new System.Diagnostics.ProcessStartInfo(exe21) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiOut.ArgumentList.Add("drift"); psiOut.ArgumentList.Add(fd21); psiOut.ArgumentList.Add("--feed"); psiOut.ArgumentList.Add(feed21);
            psiOut.ArgumentList.Add("--out"); psiOut.ArgumentList.Add(out21);
            psiOut.StandardOutputEncoding = System.Text.Encoding.UTF8;
            using (var p = System.Diagnostics.Process.Start(psiOut)!)
            {
                var so = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000);
                if (p.ExitCode != 0 || so.Length != 0) throw new Exception($"drift --out exited {p.ExitCode}, stdout {so.Length} chars");
            }
            var psiCap = new System.Diagnostics.ProcessStartInfo(exe21) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiCap.ArgumentList.Add("drift"); psiCap.ArgumentList.Add(fd21); psiCap.ArgumentList.Add("--feed"); psiCap.ArgumentList.Add(feed21);
            psiCap.StandardOutputEncoding = System.Text.Encoding.UTF8;
            string stdoutCap;
            using (var p = System.Diagnostics.Process.Start(psiCap)!)
            { stdoutCap = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000); }
            if (!File.ReadAllBytes(out21).SequenceEqual(new System.Text.UTF8Encoding(false).GetBytes(stdoutCap))) throw new Exception("--out file differs from stdout bytes");
            if (File.ReadAllBytes(out21).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })) throw new Exception("--out file has a BOM");
            File.Delete(out21);
            // sanitized stdout is byte-identical (canonical artifact bypass)
            var psiSan = new System.Diagnostics.ProcessStartInfo(exe21) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiSan.ArgumentList.Add("drift"); psiSan.ArgumentList.Add(fd21); psiSan.ArgumentList.Add("--feed"); psiSan.ArgumentList.Add(feed21); psiSan.ArgumentList.Add("--sanitized");
            psiSan.StandardOutputEncoding = System.Text.Encoding.UTF8;
            string stdoutSan;
            using (var p = System.Diagnostics.Process.Start(psiSan)!)
            { stdoutSan = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000); }
            if (stdoutSan != stdoutCap) throw new Exception("--sanitized drift stdout differs from canonical");
            if (Main(new[] { "drift", fd21, "--feed", feed21, "--out" }) != 1) throw new Exception("bare trailing --out must exit 1");
            if (Main(new[] { "drift", fd21, "--feed", feed21, "-o" }) != 1) throw new Exception("bare trailing -o must exit 1");
            var emitDir21 = Path.Combine(Path.GetTempPath(), "ua-dr21e-" + Guid.NewGuid().ToString("N")[..8]);
            if (Drift.Run(fd21, feed21, null, emitDir21).Item3 != 0) throw new Exception("emit seed failed");
            if (Drift.Run(fd21, feed21, null, emitDir21).Item3 != 3) throw new Exception("re-emit into the non-empty dir must exit 3 (stale-set refusal)");
            // all-current rerun must ALSO refuse the stale dir (the no-behind path checks the destination first)
            var feedCur21 = Path.Combine(Path.GetTempPath(), "ua-dr21cur-" + Guid.NewGuid().ToString("N")[..8] + ".json");
            File.WriteAllText(feedCur21, "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"Contoso.Payments\",\"version\":\"1.0.0\"},{\"packageId\":\"Serilog\",\"version\":\"3.1.1\"},{\"packageId\":\"Newtonsoft.Json\",\"version\":\"13.0.3\"},{\"packageId\":\"Contoso.Core\",\"version\":\"1.0.0\"}]}");
            if (Drift.Run(fd21, feedCur21, null, emitDir21).Item3 != 3)
                throw new Exception("all-current rerun into the stale dir must exit 3 — no-behind must not skip the destination check");
            File.Delete(feedCur21);
            Directory.Delete(emitDir21, true);
            // delta is OPTIONAL now (estate-first flow): a delta-less fixture LOADS and drifts normally;
            // 2-change delta still exits 3; dual-fault (fixture+feed) → 3
            var scratch21 = Path.Combine(Path.GetTempPath(), "ua-dr21x-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fd21, scratch21);
            File.Delete(Path.Combine(scratch21, "input", "delta.json"));
            if (Drift.Run(scratch21, feed21, null, null).Item3 != 0) throw new Exception("delta-less fixture must drift normally (estate-first: drift never reads the delta)");
            File.WriteAllText(Path.Combine(scratch21, "input", "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"x\",\"sourceCommitSha\":\"0\",\"changes\":[{\"id\":\"a\",\"packageName\":\"P\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"1\",\"newVersion\":\"2\"},{\"id\":\"b\",\"packageName\":\"Q\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"1\",\"newVersion\":\"2\"}]}");
            if (Drift.Run(scratch21, feed21, null, null).Item3 != 3) throw new Exception("2-change delta must exit 3");
            if (Drift.Run(scratch21, feed21 + "-absent", null, null).Item3 != 3) throw new Exception("dual fault must resolve fixture-first (exit 3)");
            Directory.Delete(scratch21, true);
            Console.WriteLine("ok   drift-cli-contract (--out==stdout no BOM; sanitized identical; refusals)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL drift-cli-contract: {ex.Message}"); }

        // permutation + swap-plan: array order never reaches the bytes; emitted delta drives a real plan (acceptance 6/8)
        try
        {
            var fd22 = Path.Combine(fixturesRoot, "F-drift");
            var scratch22 = Path.Combine(Path.GetTempPath(), "ua-dr22-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(scratch22, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(fd22, "input"))) File.Copy(f, Path.Combine(scratch22, "input", Path.GetFileName(f)));
            foreach (var f in Directory.GetFiles(Path.Combine(scratch22, "input")))
            {
                var doc = JsonDocument.Parse(File.ReadAllText(f));
                File.WriteAllText(f, CanonicalJson(doc.RootElement));
            }
            var (_, permCanon, permRc) = Drift.Run(scratch22, Path.Combine(scratch22, "input", "feed-versions.v1.json"), null, null);
            if (permRc != 0 || permCanon != File.ReadAllText(Path.Combine(fd22, "golden", "drift.v1.json")))
                throw new Exception("drift bytes depend on input array order (incl. feed packages[])");
            Directory.Delete(scratch22, true);

            // swap the emitted candidate in: the estate-spelled packageName plans to the expected affected set
            var swap22 = Path.Combine(Path.GetTempPath(), "ua-dr22x-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fd22, swap22);
            File.Copy(Path.Combine(fd22, "golden", "deltas", "Contoso.Payments.1.0.0.delta.json"), Path.Combine(swap22, "input", "delta.json"), true);
            var plan22 = LoadEngine(swap22).BuildPlan();
            var affected22 = plan22.Repos.Where(r => r.Classification == "affected").Select(r => r.Repo).ToList();
            if (!affected22.Contains("billing") || !affected22.Contains("shipping"))
                throw new Exception($"swap-plan affected set wrong: {string.Join(",", affected22)} (billing pins 1.0.0, shipping observes the package)");
            if (affected22.Contains("cleanrepo")) throw new Exception("cleanrepo does not reference Contoso.Payments");
            if (!plan22.Delta.PackageName.Contains("Contoso.Payments")) throw new Exception("delta packageName not the estate spelling");
            Directory.Delete(swap22, true);
            Console.WriteLine("ok   drift-permutation-swap-plan (order-independent bytes; candidate plans the expected set)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL drift-permutation-swap-plan: {ex.Message}"); }

        // SPEC-020 acceptance 1/4/5: F-registry golden bytes, determinism, the pinned boundary table
        try
        {
            var fr = Path.Combine(fixturesRoot, "F-registry");
            var (canonR1, rcR1) = Registry.Run(fr);
            if (rcR1 != 0 || canonR1 is null) throw new Exception($"registry exited {rcR1}");
            if (canonR1 != File.ReadAllText(Path.Combine(fr, "golden", "registry.v1.json"))) throw new Exception("registry.v1 differs from golden");
            var (canonR2, rcR2) = Registry.Run(fr);
            if (rcR2 != 0 || canonR2 != canonR1) throw new Exception("registry not deterministic");
            var docR = JsonDocument.Parse(canonR1).RootElement;
            if (docR.GetProperty("schemaVersion").GetString() != "registry.v1") throw new Exception("schemaVersion wrong");
            var prodsR = docR.GetProperty("producers");
            if (prodsR.GetArrayLength() != 1) throw new Exception($"expected exactly the corelib producer, got {prodsR.GetArrayLength()}");
            var p0 = prodsR[0];
            if (p0.GetProperty("repo").GetString() != "corelib" || p0.GetProperty("packageId").GetString() != "Contoso.Core"
                || p0.GetProperty("producedVersion").GetString() != "1.0.0" || p0.GetProperty("provenance").GetString() != "project-declared")
                throw new Exception("corelib producer row wrong (the corpus's only PackageProduced fact): " + p0.GetRawText());
            var bR = docR.GetProperty("boundary");
            List<string> L(string name) => bR.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToList();
            if (!L("internalPackages").SequenceEqual(new[] { "Contoso.Core" })) throw new Exception("internalPackages wrong: " + string.Join(",", L("internalPackages")));
            if (!L("externalPackages").SequenceEqual(new[] { "Newtonsoft.Json" })) throw new Exception("externalPackages wrong: " + string.Join(",", L("externalPackages")));
            if (!L("unknownPackages").SequenceEqual(new[] { "Contoso.Payments", "Serilog" })) throw new Exception("unknownPackages wrong: " + string.Join(",", L("unknownPackages")));
            if (bR.GetProperty("anomalies").GetProperty("producedAndDeclaredExternal").GetArrayLength() != 0) throw new Exception("no anomalies expected in the b1b shape");
            var sumR = docR.GetProperty("provenanceSummary");
            if (sumR.GetProperty("projectDeclared").GetInt32() != 1 || sumR.GetProperty("operatorDeclared").GetInt32() != 0
                || sumR.GetProperty("ciDefined").GetInt32() != 0 || string.IsNullOrEmpty(sumR.GetProperty("note").GetString()))
                throw new Exception("provenanceSummary wrong: " + sumR.GetRawText());
            Console.WriteLine("ok   registry-golden (F-registry bytes + determinism + pinned boundary table)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL registry-golden: {ex.Message}"); }

        // SPEC-020 acceptance 2: operator override — one entry, operator-declared, both provenances named in the warning
        try
        {
            var richO = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var sideO = Path.Combine(Path.GetTempPath(), "ua-rg-o-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sideO);
            File.WriteAllText(Path.Combine(sideO, "producer.json"),
                "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[{\"packageId\":\"Newtonsoft.Json\"}],\"producers\":[{\"repo\":\"corelib\",\"packageId\":\"Contoso.Core\",\"producedVersion\":\"2.0.0\"}]}");
            File.WriteAllText(Path.Combine(sideO, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"corelib\",\"team\":\"team-a\"},{\"repo\":\"svc\",\"team\":\"team-a\"}]}");
            File.Copy(Path.Combine(richO, "sidecars-estate2", "delta.json"), Path.Combine(sideO, "delta.json"));
            var outO = Path.Combine(Path.GetTempPath(), "ua-rg-oo-" + Guid.NewGuid().ToString("N")[..8]);
            var errPrevO = Console.Error;
            var swO = new System.IO.StringWriter();
            int rcO;
            try { Console.SetError(swO); rcO = Ingest.Run(new[] { Path.Combine(richO, "scans", "corelib"), Path.Combine(richO, "scans", "svc") }, outO, Path.Combine(sideO, "producer.json"), Path.Combine(sideO, "ownership.json"), Path.Combine(sideO, "delta.json")); }
            finally { Console.SetError(errPrevO); }
            if (rcO != 0) throw new Exception($"ingest exited {rcO}");
            var warnO = swO.ToString();
            if (!warnO.Contains("producer conflict") || !warnO.Contains("operator-declared") || !warnO.Contains("project-declared"))
                throw new Exception("fusion warning must name both provenances (weaker source noted): " + warnO);
            var (canonO, rcO2) = Registry.Run(outO);
            if (rcO2 != 0 || canonO is null) throw new Exception($"registry exited {rcO2}");
            var docO = JsonDocument.Parse(canonO).RootElement;
            var prodsO = docO.GetProperty("producers");
            if (prodsO.GetArrayLength() != 1) throw new Exception($"operator override must yield ONE entry, got {prodsO.GetArrayLength()}");
            var e0 = prodsO[0];
            if (e0.GetProperty("provenance").GetString() != "operator-declared" || e0.GetProperty("producedVersion").GetString() != "2.0.0")
                throw new Exception("sidecar wins with operator-declared: " + e0.GetRawText());
            var sumO = docO.GetProperty("provenanceSummary");
            if (sumO.GetProperty("operatorDeclared").GetInt32() != 1 || sumO.GetProperty("projectDeclared").GetInt32() != 0)
                throw new Exception("provenanceSummary counts wrong after override: " + sumO.GetRawText());
            Directory.Delete(outO, true); Directory.Delete(sideO, true);
            // same-version override + log-injection escape: the loser is noted on EVERY cross-source
            // duplicate (SPEC-020 §2), and sidecar-derived fields never forge log lines (Baz round 1)
            var sideS = Path.Combine(Path.GetTempPath(), "ua-rg-s-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sideS);
            File.WriteAllText(Path.Combine(sideS, "producer.json"),
                "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[{\"repo\":\"corelib\",\"packageId\":\"Contoso.Core\",\"producedVersion\":\"1.0.0\",\"provenance\":\"operator-declared\\nFAKE-LOG-LINE\"}]}");
            File.Copy(Path.Combine(richO, "sidecars-estate2", "delta.json"), Path.Combine(sideS, "delta.json"));
            File.WriteAllText(Path.Combine(sideS, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"corelib\",\"team\":\"team-a\"},{\"repo\":\"svc\",\"team\":\"team-a\"}]}");
            var outS = Path.Combine(Path.GetTempPath(), "ua-rg-so-" + Guid.NewGuid().ToString("N")[..8]);
            var errPrevS = Console.Error;
            var swS = new System.IO.StringWriter();
            int rcS;
            try { Console.SetError(swS); rcS = Ingest.Run(new[] { Path.Combine(richO, "scans", "corelib"), Path.Combine(richO, "scans", "svc") }, outS, Path.Combine(sideS, "producer.json"), Path.Combine(sideS, "ownership.json"), Path.Combine(sideS, "delta.json")); }
            finally { Console.SetError(errPrevS); }
            if (rcS != 0) throw new Exception($"same-version ingest exited {rcS}");
            var warnS = swS.ToString();
            if (!warnS.Contains("producer conflict") || !warnS.Contains("sidecar '1.0.0'") || !warnS.Contains("vs scan '1.0.0'"))
                throw new Exception("same-version override must still note the losing source: " + warnS);
            if (!warnS.Contains("\\u000aFAKE-LOG-LINE")) throw new Exception("CR/LF in sidecar fields must be escaped in warnings (never raw): " + warnS);
            if (Registry.Run(outS).Item2 != 3) throw new Exception("poisoned provenance must be refused by the registry (exit 3)");
            Directory.Delete(outS, true); Directory.Delete(sideS, true);
            // stamping with NO scan producers (Codex round 1): a producer-carrying sidecar still gets
            // provenance recorded at fusion — svc carries no PackageProduced facts
            var sideN = Path.Combine(Path.GetTempPath(), "ua-rg-n-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sideN);
            File.WriteAllText(Path.Combine(sideN, "producer.json"),
                "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[{\"repo\":\"svc\",\"packageId\":\"Contoso.Core\",\"producedVersion\":\"1.0.0\"}]}");
            File.Copy(Path.Combine(richO, "sidecars-estate2", "delta.json"), Path.Combine(sideN, "delta.json"));
            File.WriteAllText(Path.Combine(sideN, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"svc\",\"team\":\"team-a\"}]}");
            var outN = Path.Combine(Path.GetTempPath(), "ua-rg-no-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { Path.Combine(richO, "scans", "svc") }, outN, Path.Combine(sideN, "producer.json"), Path.Combine(sideN, "ownership.json"), Path.Combine(sideN, "delta.json")) != 0)
                throw new Exception("no-producer-facts ingest failed");
            var prodN = JsonDocument.Parse(File.ReadAllText(Path.Combine(outN, "input", "producer-evidence.v0.json"))).RootElement.GetProperty("producers");
            if (prodN.GetArrayLength() != 1 || prodN[0].GetProperty("provenance").GetString() != "operator-declared")
                throw new Exception("sidecar entries must be stamped even when the scans found no producers: " + prodN.GetRawText());
            Directory.Delete(outN, true); Directory.Delete(sideN, true);
            // PR5 Baz round 2: scan-vs-scan duplicates are not sidecar overrides (two projects, one
            // package id) — identical claims collapse silently, two versions warn honestly and keep
            // ordinal-first, and the cross-source "sidecar kept" warning never fires for scan-only dups
            string ProdFactJson(string id, string version, string repo = "R-dup") => JsonSerializer.Serialize(new
            {
                factId = "fact-" + repo + "-" + id + "-" + version, scanId = "s", repo = repo, commitSha = "c",
                factType = "PackageProduced", ruleId = "project.file.v1", evidenceTier = "Tier2Structural",
                evidence = new { filePath = "src/P" + version + ".csproj", startLine = 4, endLine = 5, extractorId = "ProjectFileExtractor", extractorVersion = "0.3.0" },
                properties = new Dictionary<string, object?>
                {
                    ["ecosystem"] = "nuget", ["package"] = id, ["packageName"] = id,
                    ["version"] = version, ["projectPath"] = "src/P" + version + ".csproj",
                },
            }, Json);
            var scanD = Path.Combine(Path.GetTempPath(), "ua-rg-dup-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(scanD);
            File.WriteAllText(Path.Combine(scanD, "facts.ndjson"),
                ProdFactJson("Contoso.Dup", "1.0.0") + "\n" + ProdFactJson("Contoso.Dup", "1.0.0") + "\n" + ProdFactJson("Contoso.Dup", "2.0.0") + "\n" + ProdFactJson("Contoso.Dup", "1.0.0", "R-dup/") + "\n"); // spelling tie under NormBasic
            File.Copy(Path.Combine(richO, "sidecars-estate2", "delta.json"), Path.Combine(scanD, "delta.json"));
            var outD = Path.Combine(Path.GetTempPath(), "ua-rg-dupo-" + Guid.NewGuid().ToString("N")[..8]);
            var errPrevD = Console.Error;
            var swD = new System.IO.StringWriter();
            int rcD;
            try { Console.SetError(swD); rcD = Ingest.Run(new[] { scanD }, outD, null, null, null); }
            finally { Console.SetError(errPrevD); }
            if (rcD != 0) throw new Exception($"dup ingest exited {rcD}");
            var warnD = swD.ToString();
            if (warnD.Contains("sidecar kept")) throw new Exception("scan-vs-scan duplicate must not fire the cross-source warning: " + warnD);
            if (!warnD.Contains("at 2 versions") || !warnD.Contains("'1.0.0' kept")) throw new Exception("two-version scan contradiction must warn honestly: " + warnD);
            var prodsD = JsonDocument.Parse(File.ReadAllText(Path.Combine(outD, "input", "producer-evidence.v0.json"))).RootElement.GetProperty("producers");
            if (prodsD.GetArrayLength() != 1 || prodsD[0].GetProperty("producedVersion").GetString() != "1.0.0" || prodsD[0].GetProperty("provenance").GetString() != "project-declared")
                throw new Exception("scan dedup must keep ONE ordinal-first entry: " + prodsD.GetRawText());
            if (prodsD[0].GetProperty("repo").GetString() != "R-dup")
                throw new Exception("spelling ties under NormBasic must break ordinally (R-dup before R-dup/): " + prodsD.GetRawText());
            File.WriteAllText(Path.Combine(scanD, "facts.ndjson"),
                ProdFactJson("Contoso.Dup", "1.0.0", "R-dup/") + "\n" + ProdFactJson("Contoso.Dup", "2.0.0") + "\n" + ProdFactJson("Contoso.Dup", "1.0.0") + "\n" + ProdFactJson("Contoso.Dup", "1.0.0") + "\n");
            var outD2 = Path.Combine(Path.GetTempPath(), "ua-rg-dup2-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { scanD }, outD2, null, null, null) != 0) throw new Exception("dup ingest 2 failed");
            if (File.ReadAllText(Path.Combine(outD, "input", "producer-evidence.v0.json")) != File.ReadAllText(Path.Combine(outD2, "input", "producer-evidence.v0.json")))
                throw new Exception("scan dedup must be fact-order independent");
            Directory.Delete(scanD, true); Directory.Delete(outD, true); Directory.Delete(outD2, true);
            Console.WriteLine("ok   registry-operator-override (one entry, operator-declared, warning names both provenances)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL registry-operator-override: {ex.Message}"); }

        // SPEC-020 finding 20-2: produced∩declared-external is SURFACED, never silently resolved
        try
        {
            var frA = Path.Combine(fixturesRoot, "F-registry");
            var scratchA = Path.Combine(Path.GetTempPath(), "ua-rg-a-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(frA, scratchA);
            var peAPath = Path.Combine(scratchA, "input", "producer-evidence.v0.json");
            var peA = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(peAPath))!;
            peA["externalPackages"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"packageId\":\"Contoso.Core\"}")!);
            File.WriteAllText(peAPath, peA.ToJsonString());
            var (canonA, rcA) = Registry.Run(scratchA);
            if (rcA != 0) throw new Exception($"anomaly run exited {rcA} — anomalies are report content, not failures");
            var docA = JsonDocument.Parse(canonA!).RootElement;
            var bA = docA.GetProperty("boundary");
            var anomalyA = bA.GetProperty("anomalies").GetProperty("producedAndDeclaredExternal").EnumerateArray().Select(x => x.GetString()).ToList();
            if (!anomalyA.SequenceEqual(new[] { "Contoso.Core" })) throw new Exception("anomaly must surface Contoso.Core: " + string.Join(",", anomalyA));
            List<string> LA(string name) => bA.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToList();
            if (!LA("internalPackages").Contains("Contoso.Core")) throw new Exception("produced package must stay internal");
            if (LA("externalPackages").Any(x => x.Equals("Contoso.Core", StringComparison.OrdinalIgnoreCase))) throw new Exception("external = declared AND NOT produced — the overlap must not land there");
            if (!LA("externalPackages").SequenceEqual(new[] { "Newtonsoft.Json" })) throw new Exception("externalPackages wrong under anomaly: " + string.Join(",", LA("externalPackages")));
            Directory.Delete(scratchA, true);
            Console.WriteLine("ok   registry-anomaly (produced∩external surfaced in anomalies, lists stay disjoint)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL registry-anomaly: {ex.Message}"); }

        // SPEC-020 finding 20-1/20-3: marker fallback, case-insensitive identity, null-version rows, unconsumed echoes
        try
        {
            var frI = Path.Combine(fixturesRoot, "F-registry");
            string ScratchPe(string name)
            {
                var s = Path.Combine(Path.GetTempPath(), "ua-rg-i-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(frI, s);
                return s;
            }
            // pre-spec entry, marker present ⇒ project-declared; marker absent ⇒ operator-declared
            var sM = ScratchPe("marker");
            var peM = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sM, "input", "producer-evidence.v0.json")))!;
            peM["producers"]![0]!.AsObject().Remove("provenance");
            File.WriteAllText(Path.Combine(sM, "input", "producer-evidence.v0.json"), peM.ToJsonString());
            var (cM, rcM) = Registry.Run(sM);
            if (rcM != 0 || JsonDocument.Parse(cM!).RootElement.GetProperty("producers")[0].GetProperty("provenance").GetString() != "project-declared")
                throw new Exception("in-band marker must classify a pre-spec entry project-declared");
            peM["producers"]![0]!.AsObject().Remove("evidenceNote");
            File.WriteAllText(Path.Combine(sM, "input", "producer-evidence.v0.json"), peM.ToJsonString());
            var (cM2, rcM2) = Registry.Run(sM);
            if (rcM2 != 0 || JsonDocument.Parse(cM2!).RootElement.GetProperty("producers")[0].GetProperty("provenance").GetString() != "operator-declared")
                throw new Exception("marker-less pre-spec entry must classify operator-declared");
            peM["producers"]![0]!["provenance"] = "banana";
            File.WriteAllText(Path.Combine(sM, "input", "producer-evidence.v0.json"), peM.ToJsonString());
            if (Registry.Run(sM).Item2 != 3) throw new Exception("unknown provenance value must be a typed refusal (exit 3)");
            // ci-defined entries exist ⇒ the availability note switches (never "not yet available" over a nonzero count)
            peM["producers"]![0]!["provenance"] = "ci-defined";
            File.WriteAllText(Path.Combine(sM, "input", "producer-evidence.v0.json"), peM.ToJsonString());
            var (cCi, rcCi) = Registry.Run(sM);
            if (rcCi != 0) throw new Exception($"ci-defined entry must be accepted (vocabulary), exited {rcCi}");
            var sumCi = JsonDocument.Parse(cCi!).RootElement.GetProperty("provenanceSummary");
            if (sumCi.GetProperty("ciDefined").GetInt32() != 1 || sumCi.GetProperty("note").GetString()!.Contains("not yet available"))
                throw new Exception("nonzero ciDefined must carry the present note: " + sumCi.GetRawText());
            Directory.Delete(sM, true);
            // case-insensitive identity: lockfile spelling wins; null-version rows still count; unconsumed externals echo
            var sC = ScratchPe("casing");
            var peC = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sC, "input", "producer-evidence.v0.json")))!;
            peC["externalPackages"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"packageId\":\"newtonsoft.json\"}")!); // case-variant of the consumed spelling
            peC["externalPackages"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"packageId\":\"Never.Consumed\"}")!); // never consumed — echoed
            File.WriteAllText(Path.Combine(sC, "input", "producer-evidence.v0.json"), peC.ToJsonString());
            var lockC = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sC, "input", "lockfile-rows.v2.json")))!;
            foreach (var repC in lockC["repos"]!.AsArray())
                if (repC!["repo"]!.GetValue<string>() == "svc")
                    foreach (var rowC in repC["rows"]!.AsArray())
                    {
                        var idC = rowC!["packageId"]!.GetValue<string>();
                        if (idC == "Contoso.Core") rowC["packageId"] = "contoso.core"; // case-variant consumption
                        if (idC == "Serilog") rowC["version"] = null; // null-version row: the packageId is still evidence
                    }
            File.WriteAllText(Path.Combine(sC, "input", "lockfile-rows.v2.json"), lockC.ToJsonString());
            var (cC, rcC) = Registry.Run(sC);
            if (rcC != 0) throw new Exception($"casing run exited {rcC}");
            var bC = JsonDocument.Parse(cC!).RootElement.GetProperty("boundary");
            List<string> LC(string name) => bC.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToList();
            var internalC = LC("internalPackages");
            if (internalC.Count != 1 || internalC[0] != "contoso.core")
                throw new Exception($"case-variant consumption must merge to ONE internal entry with the lockfile spelling: {string.Join(",", internalC)}");
            var externalC = LC("externalPackages");
            if (!externalC.SequenceEqual(new[] { "Never.Consumed", "Newtonsoft.Json" }))
                throw new Exception($"case-variant declaration must merge to the estate spelling + echo the unconsumed: {string.Join(",", externalC)}");
            if (!LC("unknownPackages").Contains("Serilog")) throw new Exception("null-version lockfile row must still count as consumption");
            Directory.Delete(sC, true);
            Console.WriteLine("ok   registry-identity (marker fallback; case-insensitive joins; null-version rows; unconsumed echo)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL registry-identity: {ex.Message}"); }

        // SPEC-020 acceptance 3/5: CLI contract — --out bytes, no BOM, sanitized identical, refusals, permutation
        try
        {
            var exeR = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var frX = Path.Combine(fixturesRoot, "F-registry");
            var outX = Path.Combine(Path.GetTempPath(), "ua-rg-out.tmp");
            var psiOutX = new System.Diagnostics.ProcessStartInfo(exeR) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiOutX.ArgumentList.Add("registry"); psiOutX.ArgumentList.Add(frX); psiOutX.ArgumentList.Add("--out"); psiOutX.ArgumentList.Add(outX);
            psiOutX.StandardOutputEncoding = System.Text.Encoding.UTF8;
            using (var p = System.Diagnostics.Process.Start(psiOutX)!)
            {
                var so = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000);
                if (p.ExitCode != 0 || so.Length != 0) throw new Exception($"registry --out exited {p.ExitCode}, stdout {so.Length} chars");
            }
            var psiCapX = new System.Diagnostics.ProcessStartInfo(exeR) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiCapX.ArgumentList.Add("registry"); psiCapX.ArgumentList.Add(frX);
            psiCapX.StandardOutputEncoding = System.Text.Encoding.UTF8;
            string stdoutCapX;
            using (var p = System.Diagnostics.Process.Start(psiCapX)!)
            { stdoutCapX = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000); }
            if (!File.ReadAllBytes(outX).SequenceEqual(new System.Text.UTF8Encoding(false).GetBytes(stdoutCapX))) throw new Exception("--out file differs from stdout bytes");
            if (File.ReadAllBytes(outX).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })) throw new Exception("--out file has a BOM");
            File.Delete(outX);
            var psiSanX = new System.Diagnostics.ProcessStartInfo(exeR) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true };
            psiSanX.ArgumentList.Add("registry"); psiSanX.ArgumentList.Add(frX); psiSanX.ArgumentList.Add("--sanitized");
            psiSanX.StandardOutputEncoding = System.Text.Encoding.UTF8;
            string stdoutSanX;
            using (var p = System.Diagnostics.Process.Start(psiSanX)!)
            { stdoutSanX = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000); }
            if (stdoutSanX != stdoutCapX) throw new Exception("--sanitized registry stdout differs from canonical");
            if (Main(new[] { "registry", frX, "--out" }) != 1) throw new Exception("bare trailing --out must exit 1");
            if (Main(new[] { "registry", frX, "-o" }) != 1) throw new Exception("bare trailing -o must exit 1");
            // delta is OPTIONAL now (estate-first flow): a delta-less fixture LOADS and the registry runs;
            // missing producer-evidence is still a typed 3
            var sX = Path.Combine(Path.GetTempPath(), "ua-rg-x-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(frX, sX);
            File.Delete(Path.Combine(sX, "input", "delta.json"));
            if (Registry.Run(sX).Item2 != 0) throw new Exception("delta-less fixture must registry normally (estate-first: the registry never reads the delta)");
            File.Delete(Path.Combine(sX, "input", "producer-evidence.v0.json"));
            if (Registry.Run(sX).Item2 != 3) throw new Exception("missing producer-evidence must exit 3");
            Directory.Delete(sX, true);
            // permutation: reversed input arrays never reach the bytes
            var sP = Path.Combine(Path.GetTempPath(), "ua-rg-p-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(sP, "input"));
            foreach (var f in Directory.GetFiles(Path.Combine(frX, "input"))) File.Copy(f, Path.Combine(sP, "input", Path.GetFileName(f)));
            foreach (var f in Directory.GetFiles(Path.Combine(sP, "input")))
            {
                var doc = JsonDocument.Parse(File.ReadAllText(f));
                File.WriteAllText(f, CanonicalJson(doc.RootElement));
            }
            var (canonP, rcP) = Registry.Run(sP);
            if (rcP != 0 || canonP != File.ReadAllText(Path.Combine(frX, "golden", "registry.v1.json")))
                throw new Exception("registry bytes depend on input array order");
            Directory.Delete(sP, true);
            Console.WriteLine("ok   registry-cli-contract (--out==stdout no BOM; sanitized identical; refusals; permutation)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL registry-cli-contract: {ex.Message}"); }

        // SPEC-021: F-case goldens — case-variant estate, third-spelling delta, no silent under-scoping
        try
        {
            var fc = Path.Combine(fixturesRoot, "F-case");
            var planC = Canonical.Write(LoadEngine(fc).BuildPlan());
            if (planC != File.ReadAllText(Path.Combine(fc, "golden", "plan.json"))) throw new Exception("F-case plan differs from golden");
            if (Report.Render(LoadEngine(fc).BuildPlan()) != File.ReadAllText(Path.Combine(fc, "golden", "report.md"))) throw new Exception("F-case report differs from golden");
            if (Canonical.Write(LoadEngine(fc).BuildPlan()) != planC) throw new Exception("F-case not deterministic");
            var docC = JsonDocument.Parse(planC).RootElement;
            var reposC = docC.GetProperty("repos").EnumerateArray().Select(r => (r.GetProperty("repo").GetString(), r.GetProperty("classification").GetString())).ToList();
            if (!reposC.Contains(("caseA", "affected")) || !reposC.Contains(("caseB", "affected")))
                throw new Exception("BOTH case-variant repos must classify affected: " + string.Join(",", reposC.Select(x => x.Item1 + ":" + x.Item2)));
            if (docC.GetProperty("repos").EnumerateArray().Any(r => r.GetProperty("reasons").EnumerateArray().Any(x => x.GetString()!.Contains("Serilog") && r.GetProperty("repo").GetString() == "caseB" && false))) throw new Exception("unreachable");
            // the negative: Serilog is never the target — no repo's action targets it
            if (planC.Contains("targets Serilog")) throw new Exception("Serilog (genuinely different package) must stay untouched");
            // apply.v1: the GENERATED manifest must equal the golden byte-for-byte (PR6 Baz r7: parsing
            // the committed golden would miss a generation regression that drops the conditional packageId)
            var genOut = Path.Combine(Path.GetTempPath(), "ua-pc21-gen-" + Guid.NewGuid().ToString("N")[..8]);
            if (Apply.Run(fc, null, genOut) != 0) throw new Exception("manifest-only apply run failed");
            var applyText = File.ReadAllText(Path.Combine(genOut, "apply.v1.json"));
            var applyGolden = File.ReadAllText(Path.Combine(fc, "golden", "apply.v1.json"));
            if (applyText != applyGolden) throw new Exception("generated apply.v1 differs from golden");
            Directory.Delete(genOut, true);
            var applyDoc = JsonDocument.Parse(applyText).RootElement;
            if (applyDoc.GetProperty("delta").GetProperty("packageName").GetString() != "NEWTONSOFT.JSON") throw new Exception("delta echo wrong");
            var editIds = applyDoc.GetProperty("waves").EnumerateArray()
                .SelectMany(w => w.GetProperty("units").EnumerateArray())
                .Where(u => u.TryGetProperty("edits", out _))
                .SelectMany(u => u.GetProperty("edits").EnumerateArray())
                .Select(e => (e.GetProperty("path").GetString(), e.TryGetProperty("packageId", out var pid) ? pid.GetString() : null)).ToList();
            // no checkout was given: nothing is an edit. Each repository's site is named as advisory, and the
            // site's own evidenced spelling rides the edit a verified checkout derives (acceptance 2, below)
            var bareUnits = applyDoc.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).ToList();
            if (editIds.Count != 0 || bareUnits.Any(u => u.GetProperty("action").GetString() == "edit"))
                throw new Exception("a checkout-less manifest must derive no edit: " + string.Join("|", editIds));
            foreach (var (repo, spelling) in new[] { ("caseA", "Newtonsoft.Json"), ("caseB", "newtonsoft.json") })
            {
                var unitsOf = bareUnits.Where(u => u.GetProperty("repo").GetString() == repo).ToList();
                if (unitsOf.Count != 1) throw new Exception($"exactly one unit for {repo} (got {unitsOf.Count})");
                var unit = unitsOf[0];
                var note = unit.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "";
                if (unit.GetProperty("action").GetString() != "no-edit-site" || !note.Contains("advisory — no verified checkout for " + repo, StringComparison.Ordinal) || !note.Contains("candidate sites: src/App.csproj:3 12.0.3", StringComparison.Ordinal))
                    throw new Exception($"{repo}: the site must be named as advisory (got {unit})");
            }
            Console.WriteLine("ok   pkgcase-golden (F-case: both affected, advisory without a checkout, Serilog untouched)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-golden: {ex.Message}"); }

        // SPEC-021 acceptance 2: per-repo real-CLI apply against the committed sources (patch goldens, case preserved)
        try
        {
            var fc2 = Path.Combine(fixturesRoot, "F-case");
            var richC = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            foreach (var (repo, other, spell) in new[] { ("caseA", "caseB", "Newtonsoft.Json"), ("caseB", "caseA", "newtonsoft.json") })
            {
                var scoped = Path.Combine(Path.GetTempPath(), "ua-pc21-" + repo + "-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(fc2, scoped);
                var px = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scoped, "input", "package-evidence.v0.json")))!;
                var factsArr = px["facts"]!.AsArray();
                for (int i = factsArr.Count - 1; i >= 0; i--) if (factsArr[i]!["repo"]!.GetValue<string>() == other) factsArr.RemoveAt(i);
                var covArr = px["scanCoverage"]!.AsArray();
                for (int i = covArr.Count - 1; i >= 0; i--) if (covArr[i]!["repo"]!.GetValue<string>() == other) covArr.RemoveAt(i);
                File.WriteAllText(Path.Combine(scoped, "input", "package-evidence.v0.json"), px.ToJsonString());
                var outR = Path.Combine(Path.GetTempPath(), "ua-pc21o-" + repo + "-" + Guid.NewGuid().ToString("N")[..8]);
                var repoCopy21 = Path.Combine(Path.GetTempPath(), "ua-pc21-repo-" + repo + "-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(richC, "sources", repo), repoCopy21); // a copy: the committed sources stay as committed
                BindSnapshot(repoCopy21, scoped, repo);
                var rc = Apply.Run(scoped, repoCopy21, outR);
                if (rc != 0) throw new Exception($"{repo}: apply exited {rc}");
                var patch = File.ReadAllText(Path.Combine(outR, "wave-1.patch"));
                var golden = File.ReadAllText(Path.Combine(fc2, "golden", "patches", repo, "wave-1.patch"));
                if (patch != golden) throw new Exception($"{repo}: patch differs from golden");
                if (!patch.Contains($"Include=\"{spell}\" Version=\"13.0.3\"")) throw new Exception($"{repo}: patched line must keep its original case");
                if (repo == "caseA")
                {
                    // PR6 Baz r7: an edit path escaping the checkout (or forging headers) is a typed refusal
                    var sEsc = Path.Combine(Path.GetTempPath(), "ua-pc21-esc-" + Guid.NewGuid().ToString("N")[..8]);
                    CopyDir(scoped, sEsc);
                    var pxE = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sEsc, "input", "package-evidence.v0.json")))!;
                    pxE["facts"]![0]!["path"] = "../outside.csproj";
                    File.WriteAllText(Path.Combine(sEsc, "input", "package-evidence.v0.json"), pxE.ToJsonString());
                    var outE = Path.Combine(Path.GetTempPath(), "ua-pc21-esco-" + Guid.NewGuid().ToString("N")[..8]);
                    BindSnapshot(repoCopy21, sEsc, "caseA"); // a bound checkout: the refusal below is the path's, not an unbound checkout's
                    var rcE = Apply.Run(sEsc, repoCopy21, outE);
                    if (rcE != 6) throw new Exception($"an escaping edit path must refuse (6), got {rcE}");
                    Directory.Delete(sEsc, true); if (Directory.Exists(outE)) Directory.Delete(outE, true);
                    // PR6 Codex r8: an ANCESTOR symlinked directory pointing outside must also refuse —
                    // the final file itself is a regular file, so FileInfo.LinkTarget alone would miss it
                    // PR6 Codex r10: ONLY the symlink-creation call is skippable — every other step
                    // (setup, JSON writes, the Apply.Run refusal assertion) failing must fail the suite
                    var outsideDir = Path.Combine(Path.GetTempPath(), "ua-pc21-out-" + Guid.NewGuid().ToString("N")[..8]);
                    var outsideSrc = Path.Combine(outsideDir, "src"); Directory.CreateDirectory(outsideSrc);
                    File.Copy(Path.Combine(richC, "sources", "caseA", "src", "App.csproj"), Path.Combine(outsideSrc, "App.csproj"));
                    var linkRepo = Path.Combine(Path.GetTempPath(), "ua-pc21-link-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(linkRepo);
                    File.Copy(Path.Combine(richC, "sources", "caseA", "src", "App.csproj"), Path.Combine(linkRepo, "keep.txt")); // one ordinary file: the tree binds
                    var linkPath = Path.Combine(linkRepo, "linked-src");
                    try { Directory.CreateSymbolicLink(linkPath, outsideSrc); }
                    catch (Exception exS) when (exS is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        Console.WriteLine($"note: ancestor-symlink pin skipped on this platform ({exS.GetType().Name}) — symlink creation unavailable");
                        Directory.Delete(outsideDir, true); Directory.Delete(linkRepo, true);
                        goto skippedSymlinkPin;
                    }
                    var sL = Path.Combine(Path.GetTempPath(), "ua-pc21-lf-" + Guid.NewGuid().ToString("N")[..8]);
                    CopyDir(scoped, sL);
                    var pxL = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sL, "input", "package-evidence.v0.json")))!;
                    foreach (var fl in pxL["facts"]!.AsArray()) fl!["path"] = "linked-src/App.csproj";
                    File.WriteAllText(Path.Combine(sL, "input", "package-evidence.v0.json"), pxL.ToJsonString());
                    var outL = Path.Combine(Path.GetTempPath(), "ua-pc21-lo-" + Guid.NewGuid().ToString("N")[..8]);
                    BindSnapshot(linkRepo, sL, "caseA"); // bound: the refusal is the link's, not an unbound checkout's
                    try
                    {
                        var rcL = Apply.Run(sL, linkRepo, outL);
                        if (rcL != 6) throw new Exception($"an ancestor symlink outside the checkout must refuse (6), got {rcL}"); // NEVER skippable
                    }
                    finally
                    {
                        Directory.Delete(sL, true);
                        if (Directory.Exists(outL)) Directory.Delete(outL, true);
                        Directory.Delete(outsideDir, true);
                        Directory.Delete(linkRepo, true);
                    }
                    skippedSymlinkPin:;
                }
                if (patch.Contains("Serilog") && patch.Contains("-    <PackageReference Include=\"Serilog")) throw new Exception("Serilog must not be edited");
                Directory.Delete(scoped, true); Directory.Delete(outR, true); Directory.Delete(repoCopy21, true);
            }
            // PR6 Baz round 1: a same-line neighbor carrying the IDENTICAL version attribute is never
            // rewritten — patch generation replaces exactly the verified (line, column) occurrence
            {
                var sN = Path.Combine(Path.GetTempPath(), "ua-pc21n-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(fixturesRoot, "F-case"), sN);
                var pxN = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sN, "input", "package-evidence.v0.json")))!;
                pxN["facts"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\",\"declaredConstraint\":\"12.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":1,\"endLine\":1,\"projects\":[\"src/App.csproj\"],\"commitSha\":\"c2\",\"path\":\"src/App.csproj\"}")!);
                pxN["scanCoverage"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"status\":\"complete\"}")!);
                File.WriteAllText(Path.Combine(sN, "input", "package-evidence.v0.json"), pxN.ToJsonString());
                var owN = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sN, "input", "ownership.v0.json")))!;
                owN["ownerships"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"team\":\"team-a\"}")!);
                File.WriteAllText(Path.Combine(sN, "input", "ownership.v0.json"), owN.ToJsonString());
                var repoN = Path.Combine(Path.GetTempPath(), "ua-pc21r-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(Path.Combine(repoN, "src"));
                File.WriteAllText(Path.Combine(repoN, "src", "App.csproj"),
                    "<Project><ItemGroup><PackageReference Include=\"Serilog\" Version=\"12.0.3\" /><PackageReference Include=\"newtonsoft.json\" Version=\"12.0.3\" /></ItemGroup></Project>\n");
                var outN = Path.Combine(Path.GetTempPath(), "ua-pc21s-" + Guid.NewGuid().ToString("N")[..8]);
                BindSnapshot(repoN, sN, "caseA");
                var rcN = Apply.Run(sN, repoN, outN);
                if (rcN != 0) throw new Exception($"same-line apply exited {rcN}");
                var patchN = File.ReadAllText(Path.Combine(outN, "wave-1.patch"));
                if (patchN.Contains("+") && patchN.Substring(patchN.IndexOf('+')).Contains("Serilog\" Version=\"13.0.3\""))
                    throw new Exception("the unverified same-line Serilog element must keep 12.0.3:\n" + patchN);
                if (!patchN.Contains("newtonsoft.json\" Version=\"13.0.3\"")) throw new Exception("the verified element must be rewritten:\n" + patchN);
                if (patchN.Contains("-") && patchN.Substring(patchN.IndexOf('-')).Contains("Serilog\" Version=\"12.0.3\"") && !patchN.Contains("net8.0"))
                { /* the minus side legitimately shows the original line; only the PLUS side is asserted */ }
                Directory.Delete(sN, true); Directory.Delete(repoN, true); Directory.Delete(outN, true);
            }
            Console.WriteLine("ok   pkgcase-apply-per-repo (real CLI, committed sources, patch goldens, case preserved; same-line neighbor untouched)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-apply-per-repo: {ex.Message}"); }

        // SPEC-021 acceptance 3 (R1-1): a variant-spelled lockfile row can never earn not-affected
        try
        {
            var fc3 = Path.Combine(fixturesRoot, "F-case");
            var s3 = Path.Combine(Path.GetTempPath(), "ua-pc21c-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fc3, s3);
            File.WriteAllText(Path.Combine(s3, "input", "lockfile-rows.v2.json"),
                "{\"schemaVersion\":\"lockfile-rows.v2\",\"repos\":[{\"repo\":\"caseC\",\"rows\":[{\"packageId\":\"newtonsoft.json\",\"type\":\"direct\",\"version\":\"12.0.3\",\"lockfile\":\"src/App/packages.lock.json\",\"tfm\":\"net8.0\"}]}]}");
            var px3 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(s3, "input", "package-evidence.v0.json")))!;
            px3["scanCoverage"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseC\",\"status\":\"complete\"}")!);
            File.WriteAllText(Path.Combine(s3, "input", "package-evidence.v0.json"), px3.ToJsonString());
            var ow3 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(s3, "input", "ownership.v0.json")))!;
            ow3["ownerships"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseC\",\"team\":\"team-a\"}")!);
            File.WriteAllText(Path.Combine(s3, "input", "ownership.v0.json"), ow3.ToJsonString());
            var plan3 = LoadEngine(s3).BuildPlan();
            var caseC = plan3.Repos.First(r => r.Repo == "caseC");
            if (caseC.Classification != "unknown")
                throw new Exception($"caseC must be unknown (variant row visible to the closure), got {caseC.Classification} — a false not-affected is the R1-1 hazard");
            Directory.Delete(s3, true);
            Console.WriteLine("ok   pkgcase-closure-honesty (variant lockfile row ⇒ unknown, never not-affected)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-closure-honesty: {ex.Message}"); }

        // SPEC-021 acceptance 4: cross-repo variant claims ⇒ contradiction; produced+variant-external ⇒ the F5 observables
        try
        {
            var fc4 = Path.Combine(fixturesRoot, "F-case");
            // (a) contradiction: two repos claim one id in different spellings
            var s4 = Path.Combine(Path.GetTempPath(), "ua-pc21d-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fc4, s4);
            File.WriteAllText(Path.Combine(s4, "input", "producer-evidence.v0.json"),
                "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[{\"repo\":\"caseA\",\"packageId\":\"Newtonsoft.Json\",\"producedVersion\":\"12.0.3\"},{\"repo\":\"caseB\",\"packageId\":\"newtonsoft.json\",\"producedVersion\":\"12.0.3\"}]}");
            var plan4 = LoadEngine(s4).BuildPlan();
            if (plan4.Uncertainty.Contradictions.Count != 1 || plan4.Uncertainty.Contradictions[0].Claims.Count != 2)
                throw new Exception("cross-repo variant claims must meet as ONE contradiction with both claims");
            Directory.Delete(s4, true);
            // (b) F5 observables on a variant-spelled external declaration (built on the F5 corpus shape)
            var f5 = Path.Combine(fixturesRoot, "F5-third-party-via-internal");
            var s5 = Path.Combine(Path.GetTempPath(), "ua-pc21e-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(f5, s5);
            var d5 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(s5, "input", "delta.json")))!;
            var pkg5 = d5["changes"]![0]!["packageName"]!.GetValue<string>();
            d5["changes"]![0]!["packageName"] = pkg5.ToUpperInvariant(); // a spelling externalPackages does NOT carry
            File.WriteAllText(Path.Combine(s5, "input", "delta.json"), d5.ToJsonString());
            var plan5 = LoadEngine(s5).BuildPlan();
            var prereqs5 = plan5.Waves.SelectMany(w => w.Prerequisites).ToList();
            if (!prereqs5.Any(p => p.Contains("available from the public feed"))) throw new Exception("T5 must appear once externalTarget joins case-insensitively");
            if (!plan5.Repos.Any(r => r.Reasons.Any(x => x.Contains("DECLARED external")))) throw new Exception("attribution reason must appear");
            var corroborated5 = plan5.Repos.FirstOrDefault(r => r.Confidence.Corroboration == 2);
            if (corroborated5 is not null) throw new Exception($"corroboration must degrade (carrier no longer corroborates an external target): {corroborated5.Repo} still 2");
            Directory.Delete(s5, true);
            Console.WriteLine("ok   pkgcase-contradiction-f5 (variant claims meet; T5 + attribution + corroboration degraded)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-contradiction-f5: {ex.Message}"); }

        // SPEC-021 typed rejection + mixed-repo bFact + T10 fold
        try
        {
            var fc6 = Path.Combine(fixturesRoot, "F-case");
            // (a) same-sidecar variant claims ⇒ typed load error
            var s6 = Path.Combine(Path.GetTempPath(), "ua-pc21f-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fc6, s6);
            File.WriteAllText(Path.Combine(s6, "input", "producer-evidence.v0.json"),
                "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[{\"repo\":\"caseA\",\"packageId\":\"Newtonsoft.Json\"},{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\"}]}");
            try { LoadEngine(s6).BuildPlan(); fail++; Console.WriteLine("FAIL pkgcase-load-rules (no exception on same-sidecar variants)"); }
            catch (UaException ex) when (ex.Message.Contains("case variants of one package id")) { /* expected */ }
            Directory.Delete(s6, true);
            // (b) mixed repo: BOTH spellings, the variant in a DISTINGUISHING format ⇒ bFact is
            // ordinal-first across spellings (the packages.config branch fires only if bFact were the variant)
            var s7 = Path.Combine(Path.GetTempPath(), "ua-pc21g-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fc6, s7);
            var px7 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(s7, "input", "package-evidence.v0.json")))!;
            px7["facts"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\",\"declaredConstraint\":\"12.0.3\",\"format\":\"packages.config\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"projects\":[\"src/B.csproj\"],\"commitSha\":\"c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c01\",\"path\":\"src/B.csproj\"}")!);
            File.WriteAllText(Path.Combine(s7, "input", "package-evidence.v0.json"), px7.ToJsonString());
            var plan7 = LoadEngine(s7).BuildPlan();
            var caseA7 = plan7.Repos.First(r => r.Repo == "caseA");
            if (caseA7.Reasons.Any(x => x.Contains("packages.config reference")))
                throw new Exception("bFact must be the ordinal-first spelling across variants (the variant is packages.config; the b-reason must not take that branch): " + string.Join(" | ", caseA7.Reasons));
            if (!caseA7.Reasons.Any(x => x.Contains("direct references to"))) throw new Exception("the multi-fact b-reason branch was expected: " + string.Join(" | ", caseA7.Reasons));
            Directory.Delete(s7, true);
            Console.WriteLine("ok   pkgcase-load-rules (same-sidecar variants rejected; mixed bFact ordinal-first)"); pass++;
            // (c) T10 folds case-insensitively: F10's two lockfiles spelling the id differently = ONE disagreement
            var f10 = Path.Combine(fixturesRoot, "F10-multi-lockfile-agreement");
            var s8 = Path.Combine(Path.GetTempPath(), "ua-pc21h-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(f10, s8);
            var l8 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(s8, "input", "lockfile-rows.v1.json")))!;
            var rows8 = l8["rows"]!.AsArray();
            foreach (var r8 in rows8)
                if (r8!["packageId"]!.GetValue<string>() == rows8[0]!["packageId"]!.GetValue<string>() && !ReferenceEquals(r8, rows8[0]))
                { r8["packageId"] = r8["packageId"]!.GetValue<string>().ToLowerInvariant(); r8["version"] = "9.9.9"; break; }
            File.WriteAllText(Path.Combine(s8, "input", "lockfile-rows.v1.json"), l8.ToJsonString());
            var plan8 = LoadEngine(s8).BuildPlan();
            var subj8 = (plan8.Uncertainty.Findings ?? new()).Select(f => f.Subject).ToList();
            if (subj8.Count != 1 || !subj8[0].Contains(rows8[0]!["packageId"]!.GetValue<string>()))
                throw new Exception("case-variant lockfile rows must form ONE T10 finding under the ordinal-first spelling: " + string.Join(",", subj8));
            Directory.Delete(s8, true);
            Console.WriteLine("ok   pkgcase-t10-fold (variant lockfiles ⇒ one disagreement, ordinal-first spelling)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-t10-fold: {ex.Message}"); }

        // SPEC-021 (N2): push idempotency extends across delta spellings — same logical upgrade, one branch
        try
        {
            var fc9 = Path.Combine(fixturesRoot, "F-case");
            var rich9 = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich"));
            var repo9 = Path.Combine(Path.GetTempPath(), "ua-pc21i-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(rich9, "sources", "caseA"), repo9);
            Push.Git(repo9, "init -q .", out _, out _);
            Push.Git(repo9, "config user.email ua@test", out _, out _);
            Push.Git(repo9, "config user.name ua-selftest", out _, out _);
            Push.Git(repo9, "add -A", out _, out _);
            Push.Git(repo9, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(repo9, "branch -m main", out _, out _);
            var scoped9 = Path.Combine(Path.GetTempPath(), "ua-pc21j-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fc9, scoped9);
            var px9 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scoped9, "input", "package-evidence.v0.json")))!;
            var factsArr9 = px9["facts"]!.AsArray();
            for (int i = factsArr9.Count - 1; i >= 0; i--) if (factsArr9[i]!["repo"]!.GetValue<string>() == "caseB") factsArr9.RemoveAt(i);
            var covArr9 = px9["scanCoverage"]!.AsArray();
            for (int i = covArr9.Count - 1; i >= 0; i--) if (covArr9[i]!["repo"]!.GetValue<string>() == "caseB") covArr9.RemoveAt(i);
            File.WriteAllText(Path.Combine(scoped9, "input", "package-evidence.v0.json"), px9.ToJsonString());
            scoped9 = Stating(scoped9, repo9); // the evidence states the commit the clone is at, and its origin names caseA
            var out9 = Path.Combine(Path.GetTempPath(), "ua-pc21k-" + Guid.NewGuid().ToString("N")[..8]);
            if (Push.Run(scoped9, repo9, "main", out9, false, false) != 0) throw new Exception("first push must succeed");
            var d9 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scoped9, "input", "delta.json")))!;
            d9["changes"]![0]!["packageName"] = "Newtonsoft.Json"; // same logical upgrade, different spelling
            File.WriteAllText(Path.Combine(scoped9, "input", "delta.json"), d9.ToJsonString());
            if (Push.Run(scoped9, repo9, "main", out9, false, false) != 7)
                throw new Exception("a differently-spelled delta for the same upgrade must refuse (7) — never a second branch");
            Push.Git(repo9, "for-each-ref", out var refs9, out _);
            if (refs9.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(r => r.Contains("ua/wave-")) != 1)
                throw new Exception("exactly one ua/wave-* branch may exist: " + refs9);
            ForceDelete(repo9); Directory.Delete(scoped9, true); Directory.Delete(out9, true);
            Console.WriteLine("ok   pkgcase-push-spelling-idempotency (variant-spelling delta refuses; one branch)"); pass++;

        // PR6 Codex round 3: the STATIC mirror map follows the newest Engine ctor — an older engine's
        // plan must not re-Norm producer rows through a newer engine's ownership. Snapshot at ctor.
        try
        {
            var f1b = Path.Combine(fixturesRoot, "F1b-independent-versioning");
            var sA = Path.Combine(Path.GetTempPath(), "ua-pc21-mirA-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(f1b, sA);
            // re-spell the independent-line producer rows as an ALIAS of R1 (resolves to R1 via mirrors)
            var peA = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sA, "input", "producer-evidence.v0.json")))!;
            foreach (var pr in peA["producers"]!.AsArray())
                if (pr!["packageId"]!.GetValue<string>() is var pid && (pid == "P9" || pid == "P10"))
                    pr["repo"] = "R1-alias";
            File.WriteAllText(Path.Combine(sA, "input", "producer-evidence.v0.json"), peA.ToJsonString());
            var owA = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sA, "input", "ownership.v0.json")))!;
            owA["mirrors"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{ \"canonical\": \"R1\", \"aliases\": [\"R1-alias\"] }")!);
            File.WriteAllText(Path.Combine(sA, "input", "ownership.v0.json"), owA.ToJsonString());
            var engineA = LoadEngine(sA);
            var engineB = LoadEngine(Path.Combine(fixturesRoot, "F-case")); // newer ctor: mirrors reset, EMPTY
            var planA = engineA.BuildPlan();
            var gapsA = string.Join("\n", planA.Uncertainty.Gaps.Select(g2 => g2.Subject));
            if (!gapsA.Contains("R1 release coupling"))
                throw new Exception("engine A's aliased producer must keep its versioning evidence after engine B's ctor cleared the static mirrors: " + gapsA);
            var unitA = planA.Waves.SelectMany(w2 => w2.ReleaseUnits).FirstOrDefault(u2 => u2.Repo == "R1");
            if (unitA?.Notes is not { Count: > 0 } || !unitA.Notes.Any(n2 => n2.Contains("ASSUMPTION FLAGGED")))
                throw new Exception("the independent-versioning note must survive the newer engine's ctor");
            Directory.Delete(sA, true);
            Console.WriteLine("ok   pkgcase-static-mirrors (older engine's plan never re-Norms through a newer engine's mirrors)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-static-mirrors: {ex.Message}"); }

        // PR6 Codex round 4: a satisfied pin must not hide an unresolved variant site — N4 only when
        // EVERY pin-bearing site was evaluated; a redacted/range/unlocated sibling forces the N3 note
        try
        {
            var fcU = Path.Combine(fixturesRoot, "F-case");
            var sU = Path.Combine(Path.GetTempPath(), "ua-pc21-u-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fcU, sU);
            var pxU = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sU, "input", "package-evidence.v0.json")))!;
            pxU["facts"] = new System.Text.Json.Nodes.JsonArray(
                System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"Newtonsoft.Json\",\"declaredConstraint\":\"14.0.0\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"projects\":[\"src/App.csproj\"],\"commitSha\":\"c3\",\"path\":\"src/App.csproj\"}")!,
                System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\",\"declaredConstraint\":\"redacted:abc\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":4,\"projects\":[\"src/App.csproj\"],\"commitSha\":\"c3\",\"path\":\"src/App.csproj\"}")!);
            pxU["scanCoverage"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"status\":\"complete\"}")!);
            File.WriteAllText(Path.Combine(sU, "input", "package-evidence.v0.json"), pxU.ToJsonString());
            var owU = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sU, "input", "ownership.v0.json")))!;
            owU["ownerships"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"team\":\"team-a\"}")!);
            File.WriteAllText(Path.Combine(sU, "input", "ownership.v0.json"), owU.ToJsonString());
            var mU = Apply.BuildManifest(LoadEngine(sU), LoadEngine(sU).BuildPlan());
            var unitU = mU.Waves.SelectMany(w2 => w2.Units).Single();
            if (unitU.Note is null || !unitU.Note.Contains("constraint for") || !unitU.Note.Contains("redacted"))
                throw new Exception("an unresolved variant site must surface N3 (constraint kind), never a satisfied-only N4: " + unitU.Note);
            Directory.Delete(sU, true);
            // PR6 Codex r5: an unlocated EXACT pin is an evidence gap — N3 must say so, never
            // "ranged-or-prerelease" (the operator would rewrite a valid constraint)
            {
                var sV = Path.Combine(Path.GetTempPath(), "ua-pc21-v-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(fcU, sV);
                var pxV = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sV, "input", "package-evidence.v0.json")))!;
                var f0 = pxV["facts"]![0]!;
                pxV["facts"] = new System.Text.Json.Nodes.JsonArray(
                    f0.DeepClone(),
                    System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\",\"declaredConstraint\":\"12.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"projects\":[],\"commitSha\":\"c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c01\",\"path\":\"src/App.csproj\"}")!); // exact pin, NO line — at the revision of the row beside it
                File.WriteAllText(Path.Combine(sV, "input", "package-evidence.v0.json"), pxV.ToJsonString());
                // edits are derived against a checkout bound to the evidence: here an immutable tree at its revision
                var eV = LoadEngine(sV);
                var dirV = Path.Combine(Path.GetTempPath(), "ua-pc21-v-src-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sources", "caseA"), dirV);
                BindSnapshot(dirV, sV, "caseA");
                var mV = Apply.BuildManifest(eV, eV.BuildPlan(), CheckoutBinding.Bind(dirV, eV.RepoOfOrigin, eV.RepoNamed, r => eV.EvidenceRevision(r)).Checkout ?? throw new Exception("the snapshot did not bind"));
                var unitV = mV.Waves.SelectMany(w2 => w2.Units).Single(u2 => u2.Repo == "caseA");
                if (unitV.Edits is not { Count: 1 } || unitV.Edits[0].PackageId != "Newtonsoft.Json")
                    throw new Exception("the located stale pin still edits");
                var unlocV = mV.Waves.SelectMany(w2 => w2.Units).FirstOrDefault(u2 => u2.Repo != "caseA");
                if (unlocV is not null) throw new Exception("unreachable — one repo fixture");
                if (unitV.Action != "edit") throw new Exception("expected the edit unit; got " + unitV.Action);
                // now the satisfied+unlocated shape: satisfied located pin + unlocated exact variant ⇒ N3 says location
                var sW = Path.Combine(Path.GetTempPath(), "ua-pc21-w-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(fcU, sW);
                var pxW = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(sW, "input", "package-evidence.v0.json")))!;
                pxW["facts"] = new System.Text.Json.Nodes.JsonArray(
                    System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"Newtonsoft.Json\",\"declaredConstraint\":\"14.0.0\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"projects\":[],\"commitSha\":\"c5\",\"path\":\"src/App.csproj\"}")!,
                    System.Text.Json.Nodes.JsonNode.Parse("{\"repo\":\"caseA\",\"packageId\":\"newtonsoft.json\",\"declaredConstraint\":\"12.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"projects\":[],\"commitSha\":\"c5\",\"path\":\"src/App.csproj\"}")!);
                File.WriteAllText(Path.Combine(sW, "input", "package-evidence.v0.json"), pxW.ToJsonString());
                var mW = Apply.BuildManifest(LoadEngine(sW), LoadEngine(sW).BuildPlan());
                var unitW = mW.Waves.SelectMany(w2 => w2.Units).Single();
                if (unitW.Note is null || !unitW.Note.Contains("no evidenced location") || unitW.Note.Contains("ranged-or-prerelease"))
                    throw new Exception("an unlocated exact pin must be diagnosed as a location gap: " + unitW.Note);
                Directory.Delete(sV, true); Directory.Delete(sW, true); if (Directory.Exists(dirV)) Directory.Delete(dirV, true);
            }
            Console.WriteLine("ok   pkgcase-n4-honesty (satisfied pin + redacted variant ⇒ N3, never a hidden site; unlocated exact ⇒ location gap)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-n4-honesty: {ex.Message}"); }

        // SPEC-020 §2b consuming half (tracemap #851): ci-workflow producer facts — real-byte e2e
        string? sideC = null, outC = null;
        try
        {
            sideC = Path.Combine(Path.GetTempPath(), "ua-ci21-side-" + Guid.NewGuid().ToString("N")[..8]);
            outC = Path.Combine(Path.GetTempPath(), "ua-ci21-out-" + Guid.NewGuid().ToString("N")[..8]);
            var fcC = Path.Combine(fixturesRoot, "F-ci");
            var richC = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "ci-scans"));
            // REAL ingest over the committed --index-ci-producers scans (pure-CI, both-sources, versionless)
            Directory.CreateDirectory(sideC);
            File.WriteAllText(Path.Combine(sideC, "producer.json"), "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[]}");
            File.WriteAllText(Path.Combine(sideC, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"pure-ci\",\"team\":\"team-a\"},{\"repo\":\"both\",\"team\":\"team-a\"},{\"repo\":\"vers\",\"team\":\"team-a\"}]}");
            File.WriteAllText(Path.Combine(sideC, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"ci\",\"packageName\":\"Contoso.Sample\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"0.1.0\",\"newVersion\":\"0.2.0\"}]}");
            var errPrevC = Console.Error;
            var swC = new System.IO.StringWriter();
            int rcC;
            try { Console.SetError(swC); rcC = Ingest.Run(new[] { Path.Combine(richC, "pureci"), Path.Combine(richC, "bothsources"), Path.Combine(richC, "versionless") }, outC, Path.Combine(sideC, "producer.json"), Path.Combine(sideC, "ownership.json"), Path.Combine(sideC, "delta.json")); }
            finally { Console.SetError(errPrevC); }
            if (rcC != 0) throw new Exception($"ci ingest exited {rcC}");
            var warnC = swC.ToString();
            if (!warnC.Contains("producer precedence for both/Contoso.Core") || !warnC.Contains("ci-defined '9.9.9' kept over project-declared '1.0.0'"))
                throw new Exception("cross-source precedence must note the loser with both provenances: " + warnC);
            // the GENERATED ingest artifacts must equal the fixture's inputs (PR7 Baz r2: converter
            // regressions must not pass because the warnings happened to match) — then the goldens
            foreach (var gen in Directory.GetFiles(Path.Combine(fcC, "input")))
            {
                var produced = Path.Combine(outC, "input", Path.GetFileName(gen));
                if (!File.Exists(produced) || !File.ReadAllBytes(produced).SequenceEqual(File.ReadAllBytes(gen))) // BYTES — encoding/BOM differences are differences (PR7 Codex r3)
                    throw new Exception($"generated ingest artifact differs from the F-ci fixture input: {Path.GetFileName(gen)} — {FirstByteDiff(produced, gen)}");
            }
            if (Directory.GetFiles(Path.Combine(outC, "input")).Length != Directory.GetFiles(Path.Combine(fcC, "input")).Length)
                throw new Exception("generated input set differs from the fixture's");
            // fixture goldens: plan/report/registry byte-exact + determinism + the pinned assertions
            if (Canonical.Write(LoadEngine(fcC).BuildPlan()) != File.ReadAllText(Path.Combine(fcC, "golden", "plan.json"))) throw new Exception("F-ci plan differs from golden");
            if (Report.Render(LoadEngine(fcC).BuildPlan()) != File.ReadAllText(Path.Combine(fcC, "golden", "report.md"))) throw new Exception("F-ci report differs from golden");
            var (regC, regRcC) = Registry.Run(fcC);
            if (regRcC != 0 || regC != File.ReadAllText(Path.Combine(fcC, "golden", "registry.v1.json"))) throw new Exception("F-ci registry differs from golden");
            if (Registry.Run(fcC).Item1 != regC) throw new Exception("F-ci registry not deterministic");
            var docC = JsonDocument.Parse(regC!).RootElement;
            var sumC = docC.GetProperty("provenanceSummary");
            if (sumC.GetProperty("ciDefined").GetInt32() != 3 || sumC.GetProperty("projectDeclared").GetInt32() != 0)
                throw new Exception("ciDefined must count 3 real ci-workflow entries: " + sumC.GetRawText());
            if (sumC.GetProperty("note").GetString()!.Contains("not yet available"))
                throw new Exception("the availability note must flip to the present variant over nonzero ciDefined");
            var prodsC = docC.GetProperty("producers").EnumerateArray()
                .Where(p2 => p2.GetProperty("repo").GetString() == "both").ToList();
            if (prodsC.Count != 1 || prodsC[0].GetProperty("provenance").GetString() != "ci-defined" || prodsC[0].GetProperty("producedVersion").GetString() != "9.9.9")
                throw new Exception("precedence yields ONE ci-defined entry for both/Contoso.Core");
            var versC2 = docC.GetProperty("producers").EnumerateArray()
                .First(p2 => p2.GetProperty("repo").GetString() == "vers");
            if (versC2.TryGetProperty("producedVersion", out _))
                throw new Exception("an unresolvable template version omits producedVersion entirely (never guessed)");
            Console.WriteLine("ok   ci-provenance-real-e2e (real #851 scans: ci-defined at fusion, precedence notes loser, note flips, versionless honest)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ci-provenance-real-e2e: {ex.Message}"); }
        finally
        {
            // PR7 Baz r4: every assertion path removes the run-owned scratch dirs
            if (Directory.Exists(sideC)) Directory.Delete(sideC, true);
            if (Directory.Exists(outC)) Directory.Delete(outC, true);
        }

        // SPEC-020 §2b: operator > ci at the merge; same-source two versions stay a self-contradiction;
        // the pre-spec marker fallback classifies a provenance-less ci entry as project-declared (honest pre-spec)
        try
        {
            var fcD = Path.Combine(fixturesRoot, "F-ci");
            // the operator > ci merge: a sidecar claiming the ci-discovered package wins, warning names both provenances
            var richD = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "ci-scans"));
            var sideD = Path.Combine(Path.GetTempPath(), "ua-ci21-side2-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sideD);
            File.WriteAllText(Path.Combine(sideD, "producer.json"), "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[],\"producers\":[{\"repo\":\"pure-ci\",\"packageId\":\"Contoso.Sample\",\"producedVersion\":\"0.0.1\"}]}");
            File.WriteAllText(Path.Combine(sideD, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"pure-ci\",\"team\":\"team-a\"}]}");
            File.WriteAllText(Path.Combine(sideD, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"ci\",\"packageName\":\"Contoso.Sample\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"0.0.1\",\"newVersion\":\"0.2.0\"}]}");
            var outD = Path.Combine(Path.GetTempPath(), "ua-ci21-out2-" + Guid.NewGuid().ToString("N")[..8]);
            var errPrevD = Console.Error;
            var swD = new System.IO.StringWriter();
            int rcD2;
            try { Console.SetError(swD); rcD2 = Ingest.Run(new[] { Path.Combine(richD, "pureci") }, outD, Path.Combine(sideD, "producer.json"), Path.Combine(sideD, "ownership.json"), Path.Combine(sideD, "delta.json")); }
            finally { Console.SetError(errPrevD); }
            if (rcD2 != 0) throw new Exception($"operator-override ingest exited {rcD2}");
            if (!swD.ToString().Contains("operator-declared") || !swD.ToString().Contains("ci-defined"))
                throw new Exception("operator>ci conflict must name both provenances: " + swD);
            var peD = JsonDocument.Parse(File.ReadAllText(Path.Combine(outD, "input", "producer-evidence.v0.json"))).RootElement;
            var pureD2 = peD.GetProperty("producers").EnumerateArray().Where(p2 => p2.GetProperty("repo").GetString() == "pure-ci").ToList();
            if (pureD2.Count != 1 || pureD2[0].GetProperty("provenance").GetString() != "operator-declared" || pureD2[0].GetProperty("producedVersion").GetString() != "0.0.1")
                throw new Exception("operator wins over ci with ONE entry: " + pureD2[0].GetRawText());
            Directory.Delete(sideD, true); Directory.Delete(outD, true);
            // PR7 Codex r1: per-class contradiction + loser dedup — synthetic ci+project facts
            {
                string CiFact(string id, string? version, string kind = "ci-workflow") => JsonSerializer.Serialize(new
                {
                    factId = "f-" + kind + "-" + id + "-" + (version ?? "none"), scanId = "s", repo = "R-ci", commitSha = "c",
                    factType = "PackageProduced", ruleId = "project.file.v1", evidenceTier = "Tier2Structural",
                    evidence = new { filePath = ".github/workflows/pack.yml", startLine = 8, endLine = 8, extractorId = "CiWorkflowProducerExtractor", extractorVersion = "0.1.0" },
                    properties = new Dictionary<string, object?>
                    {
                        ["ecosystem"] = "nuget", ["package"] = id, ["packageName"] = id,
                        ["sourceKind"] = kind, ["manifestKind"] = kind == "ci-workflow" ? "github-workflow" : "csproj",
                        ["workflowPath"] = ".github/workflows/pack.yml",
                        ["version"] = version,
                    },
                }, Json);
                var scanE = Path.Combine(Path.GetTempPath(), "ua-ci21-mix-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(scanE);
                File.WriteAllText(Path.Combine(scanE, "facts.ndjson"), string.Join("\n", new[]
                {
                    CiFact("Contoso.Mix", "3.0.0"),                                  // ci winner
                    CiFact("Contoso.Mix", "1.0.0", "build-file"), CiFact("Contoso.Mix", "2.0.0", "build-file"), // project class contradicts ITSELF
                    CiFact("Contoso.Mix", "1.0.0", "build-file"),                    // identical duplicate loser — precedence warning fires ONCE per distinct claim
                }) + "\n");
                File.Copy(Path.Combine(richD, "..", "sidecars-estate2", "delta.json"), Path.Combine(scanE, "delta.json"));
                var outE = Path.Combine(Path.GetTempPath(), "ua-ci21-mixo-" + Guid.NewGuid().ToString("N")[..8]);
                var errPrevE = Console.Error;
                var swE = new System.IO.StringWriter();
                int rcE;
                try { Console.SetError(swE); rcE = Ingest.Run(new[] { scanE }, outE, null, null, null); }
                finally { Console.SetError(errPrevE); }
                if (rcE != 0) throw new Exception($"mixed ingest exited {rcE}");
                var warnE = swE.ToString();
                var precCount = System.Text.RegularExpressions.Regex.Matches(warnE, "producer precedence for").Count;
                if (precCount != 2) throw new Exception($"precedence warnings fire once per DISTINCT losing claim (1.0.0 once, 2.0.0 once): {precCount}\n{warnE}");
                if (!warnE.Contains("within project-declared claims") || !warnE.Contains("at 2 versions"))
                    throw new Exception("a losing class contradicting ITSELF must still get the self-contradiction diagnostic: " + warnE);
                // the evidence inversion (PR7 Baz r6): a VERSIONLESS ci claim must not drop a concrete
                // project version — the versioned claim persists with its version and its own provenance
                {
                    string? scanF = null, outF = null;
                    try
                    {
                    scanF = Path.Combine(Path.GetTempPath(), "ua-ci21-inv-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(scanF);
                    // the shadow carries a CASE-VARIANT spelling (PR7 Codex r8): it must adopt the
                    // winner's identity, never trip the loader's same-sidecar rejection
                    File.WriteAllText(Path.Combine(scanF, "facts.ndjson"),
                        CiFact("contoso.inv", null) + "\n" + CiFact("Contoso.Inv", "1.0.0", "build-file") + "\n");
                    File.Copy(Path.Combine(richD, "..", "sidecars-estate2", "delta.json"), Path.Combine(scanF, "delta.json"));
                    outF = Path.Combine(Path.GetTempPath(), "ua-ci21-invo-" + Guid.NewGuid().ToString("N")[..8]);
                    var errPrevF = Console.Error;
                    var swF = new System.IO.StringWriter();
                    int rcF;
                    try { Console.SetError(swF); rcF = Ingest.Run(new[] { scanF }, outF, null, null, null); }
                    finally { Console.SetError(errPrevF); }
                    if (rcF != 0) throw new Exception($"inversion ingest exited {rcF}");
                    if (!swF.ToString().Contains("evidence beats unevidence"))
                        throw new Exception("the versionless-ci loser must be noted with the inversion rationale: " + swF);
                    var peF = JsonDocument.Parse(File.ReadAllText(Path.Combine(outF, "input", "producer-evidence.v0.json"))).RootElement;
                    var invRows = peF.GetProperty("producers").EnumerateArray().ToList();
                    if (invRows.Any(r2 => r2.GetProperty("packageId").GetString() != "Contoso.Inv"))
                        throw new Exception("shadow rows must adopt the winner's spelling: " + peF.GetRawText());
                    var invVersioned = invRows.Single(r2 => r2.TryGetProperty("producedVersion", out _));
                    if (invVersioned.GetProperty("producedVersion").GetString() != "1.0.0" || invVersioned.GetProperty("provenance").GetString() != "project-declared")
                        throw new Exception("the CONCRETE project version must survive a versionless ci claim: " + invVersioned.GetRawText());
                    JsonElement? invShadow = invRows.FirstOrDefault(r2 => !r2.TryGetProperty("producedVersion", out _));
                    if (invShadow is null || invShadow.Value.GetProperty("provenance").GetString() != "ci-defined")
                        throw new Exception("the versionless ci claim must persist ALONGSIDE (the ci source exists — the registry must not read it as absent): " + peF.GetRawText());
                    }
                    finally { if (Directory.Exists(scanF)) Directory.Delete(scanF, true); if (Directory.Exists(outF)) Directory.Delete(outF, true); } // PR7 Codex r7: failure paths clean up too
                }
                // the both-versionless seam (2026-11-09 live estate finding, DoorCodes): a versionless
                // ci claim AND a versionless project claim for one package — ci wins the class rank and
                // the project shadow must NOT surface (the winner already dominates it; a second row
                // read the package as both ci-defined AND project-declared). The inversion shadow above
                // is the only legitimate shadow: the HIGHER-class loser kept visible.
                {
                    string? scanG = null, outG = null;
                    try
                    {
                    scanG = Path.Combine(Path.GetTempPath(), "ua-ci21-dual-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(scanG);
                    File.WriteAllText(Path.Combine(scanG, "facts.ndjson"),
                        CiFact("contoso.dual", null) + "\n" + CiFact("Contoso.Dual", null, "build-file") + "\n");
                    File.Copy(Path.Combine(richD, "..", "sidecars-estate2", "delta.json"), Path.Combine(scanG, "delta.json"));
                    outG = Path.Combine(Path.GetTempPath(), "ua-ci21-dualo-" + Guid.NewGuid().ToString("N")[..8]);
                    var errPrevG = Console.Error;
                    var swG = new System.IO.StringWriter();
                    int rcG;
                    try { Console.SetError(swG); rcG = Ingest.Run(new[] { scanG }, outG, null, null, null); }
                    finally { Console.SetError(errPrevG); }
                    if (rcG != 0) throw new Exception($"dual ingest exited {rcG}");
                    var peG = JsonDocument.Parse(File.ReadAllText(Path.Combine(outG, "input", "producer-evidence.v0.json"))).RootElement;
                    var dualRows = peG.GetProperty("producers").EnumerateArray()
                        .Where(r2 => r2.GetProperty("packageId").GetString()!.Equals("Contoso.Dual", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (dualRows.Count != 1) throw new Exception($"both-versionless claims must fuse to ONE boundary row, got {dualRows.Count}: {peG.GetRawText()}");
                    if (dualRows[0].GetProperty("provenance").GetString() != "ci-defined")
                        throw new Exception("ci must win the class rank on equal (versionless) evidence: " + dualRows[0].GetRawText());
                    }
                    finally { if (Directory.Exists(scanG)) Directory.Delete(scanG, true); if (Directory.Exists(outG)) Directory.Delete(outG, true); }
                }
                var peE = JsonDocument.Parse(File.ReadAllText(Path.Combine(outE, "input", "producer-evidence.v0.json"))).RootElement;
                var mixE = peE.GetProperty("producers").EnumerateArray().Single();
                if (mixE.GetProperty("producedVersion").GetString() != "3.0.0" || mixE.GetProperty("provenance").GetString() != "ci-defined")
                    throw new Exception("ci wins the package: " + mixE.GetRawText());
                Directory.Delete(scanE, true); Directory.Delete(outE, true);
            }
            Console.WriteLine("ok   ci-provenance-precedence (operator > ci > project; conflict names both provenances; per-class contradictions; deduped losers)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL ci-provenance-precedence: {ex.Message}"); }

        // SPEC-023: ua export-packet — the HACP seam (wave -> task packet, v0.3-candidate)
        try
        {
            // JCS unit pins (RFC 8785): UTF-16 key order, compact form, escaping, ints
            if (Packet.Jcs(new List<(string, object)> { ("b", 1), ("a", new List<string> { "x" }) }) != "{\"a\":[\"x\"],\"b\":1}")
                throw new Exception("JCS key ordering/compact form wrong");
            // escaping pin (RFC 8785): short escapes, \u00XX controls, non-ASCII literal — built
            // from plain variables so the TEST carries no double-escaping ambiguity
            var q = "\"";
            var bs = "\\";
            var jcsIn = "he\nllo " + q + "q" + q + " " + bs + " " + (char)1 + " \u00e9";
            var jcsWant = q + "he\\nllo " + bs + q + "q" + bs + q + " " + bs + bs + " \\u0001 \u00e9" + q;
            if (Packet.Jcs(jcsIn) != jcsWant)
                throw new Exception($"JCS escaping wrong: {Packet.Jcs(jcsIn)}");
            // determinism + the three wave shapes over corpus fixtures + samplerepos
            var (pk1, rc1) = Packet.Run(Path.Combine(fixturesRoot, "F3b-conflicting-producers"), 1);
            if (rc1 != 0 || pk1 is null) throw new Exception($"F3b export exited {rc1}");
            if (Packet.Run(Path.Combine(fixturesRoot, "F3b-conflicting-producers"), 1).Item1 != pk1) throw new Exception("packet not deterministic");
            if (pk1.Contains("\r")) throw new Exception("packet carries CR");
            var d3b = JsonDocument.Parse(pk1).RootElement;
            if (d3b.GetProperty("recordKind").GetString() != "hacp.v0_3_candidate.task_packet" || d3b.GetProperty("schemaVersion").GetString() != "hacp-0.3-candidate")
                throw new Exception("consts wrong");
            if (!d3b.GetProperty("profileRefs")[0].GetString()!.Contains("ua-hacp-profile-v0.1")) throw new Exception("profile ref missing");
            var stops3b = d3b.GetProperty("stopConditions").EnumerateArray().Select(s => s.GetString()!).ToList();
            if (stops3b.Count != 1 || !stops3b[0].Contains("P5 producer") || !stops3b[0].Contains("R1 claims P5") || !stops3b[0].Contains("R6 claims P5"))
                throw new Exception("blockedOn must resolve to the contradiction's subject AND both claims: " + string.Join("|", stops3b));
            var pid3b = d3b.GetProperty("packetId").GetString()!;
            var pidSuffix = pid3b[(pid3b.LastIndexOf('-') + 1)..];
            if (!pid3b.Contains("-to-") || !pid3b.Contains("-wave-1") || pidSuffix.Length != 64 || !pidSuffix.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new Exception("packetId must carry the full delta identity (old-to-new), the wave, AND the 64-hex tuple digest: " + pid3b);
            // the adversarial collision the suffix exists to kill: same delimiters, different tuples
            var h1 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("P\01\02-to-3\01"))).ToLowerInvariant()[..8];
            var h2 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("P\01-to-2\03\01"))).ToLowerInvariant()[..8];
            if (h1 == h2) throw new Exception("tuple digests must distinguish delimiter-identical adversarial versions");
            var ev3b = d3b.GetProperty("expectedEvidence").EnumerateArray().Select(s => s.GetString()!).ToList();
            if (!ev3b.Any(s => s.StartsWith("delta: ") && s.Contains("->")))
                throw new Exception("the delta target line must ride expectedEvidence");
            // the digest self-recomputes (structure-level cross-check; the byte-level cross-check
            // against the reference canonicalize lib ran at implementation and is recorded in the PR)
            var bodyRows = new List<(string, object)> { ("recordKind", "hacp.v0_3_candidate.task_packet"), ("n", 1) };
            if (!Packet.VerifyDigest(pk1!)) throw new Exception("the EMITTED packet's digest must verify through the independent round-trip path");
            // ready-wave fallback + gated shapes via the samplerepos harness outputs (integration truth)
            var sr = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "samplerepos", "out"));
            if (Directory.Exists(sr))
            {
                var (core, rcC) = Packet.Run(Path.Combine(sr, "fixture-core"), 1);
                if (rcC != 0) throw new Exception($"samplerepos core export exited {rcC}");
                var sc = JsonDocument.Parse(core!).RootElement.GetProperty("stopConditions").EnumerateArray().Select(s => s.GetString()!).ToList();
                if (sc.Count != 1 || !sc[0].Contains("gates clear; executor preserves idempotency-by-refusal"))
                    throw new Exception("ready wave must carry the fallback stop-condition: " + string.Join("|", sc));
                var (diesel, rcD) = Packet.Run(Path.Combine(sr, "fixture-diesel"), 1);
                if (rcD != 0) throw new Exception($"samplerepos diesel export exited {rcD}");
                var sd = JsonDocument.Parse(diesel!).RootElement.GetProperty("stopConditions").EnumerateArray().Select(s => s.GetString()!).ToList();
                if (!sd.Any(s => s.Contains("available from the public feed")) || !sd.Any(s => s.Contains("external ground-crew releases")))
                    throw new Exception("the gated Diesel wave must carry T5 + T6 verbatim: " + string.Join("|", sd));
                if (diesel == core) throw new Exception("two fixtures must not emit identical packets");
            }
            else Console.WriteLine("note: samplerepos outputs absent — harness packet checks skipped (run samplerepos/build.ps1 for the integration tier)");
            // refusals: missing wave; caps
            if (Packet.Run(Path.Combine(fixturesRoot, "F3b-conflicting-producers"), 99).Item2 != 1)
                throw new Exception("a missing wave index must refuse (exit 1)");
            Console.WriteLine("ok   hacp-packet-export (JCS pins; consts; blockedOn resolution; ready fallback; T5/T6 gates; determinism; refusals)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL hacp-packet-export: {ex.Message}"); }

        // SPEC-024: ua audit — advisory truth x inventory x boundary
        try
        {
            var fa = Path.Combine(fixturesRoot, "F-audit");
            var advPath = Path.Combine(fa, "input", "advisory-versions.v1.json");
            // golden + determinism + permutation
            var (a1, r1) = Audit.Run(fa, advPath);
            if (r1 != 0 || a1 is null) throw new Exception($"audit exited {r1}");
            if (a1 != File.ReadAllText(Path.Combine(fa, "golden", "audit.v1.json"))) throw new Exception("audit.v1 differs from golden");
            if (Audit.Run(fa, advPath).Item1 != a1) throw new Exception("audit not deterministic");
            var d = JsonDocument.Parse(a1).RootElement;
            if (d.GetProperty("schemaVersion").GetString() != "audit.v1") throw new Exception("schemaVersion");
            var s = d.GetProperty("summary");
            // the pinned arithmetic table (verified by hand against the fixture):
            if (s.GetProperty("packagesObserved").GetInt32() != 4 || s.GetProperty("packagesListed").GetInt32() != 4
                || s.GetProperty("affectedInstallations").GetInt32() != 5 || s.GetProperty("notAffectedInstallations").GetInt32() != 2
                || s.GetProperty("unclassifiedInstallations").GetInt32() != 1 || s.GetProperty("advisoriesWithAffected").GetInt32() != 4)
                throw new Exception("summary table wrong: " + s.GetRawText());
            var bb = s.GetProperty("byBoundaryAffected");
            if (bb.GetProperty("internal").GetInt32() != 2 || bb.GetProperty("external").GetInt32() != 1 || bb.GetProperty("unknown").GetInt32() != 2)
                throw new Exception("byBoundaryAffected wrong: " + bb.GetRawText());
            var advEcho = d.GetProperty("advisories");
            if (advEcho.GetProperty("advisoryCount").GetInt32() != 9 || advEcho.GetProperty("consideredCount").GetInt32() != 9)
                throw new Exception("advisory counts wrong");
            // the showcase rows: padding tier, verbatim-prerelease tier, A1/A2 reasons, export-gap, anomaly, dual-advisory reason survival
            var pkgs = d.GetProperty("packages").EnumerateArray().ToDictionary(p2 => p2.GetProperty("packageId").GetString());
            var shared = pkgs["Contoso.Shared"];
            if (shared.GetProperty("boundary").GetString() != "internal" || shared.GetProperty("anomaly").GetString() != "producedAndDeclaredExternal")
                throw new Exception("anomaly package must be internal + anomaly named");
            var f5 = shared.GetProperty("findings").EnumerateArray().First(f2 => f2.GetProperty("advisoryId").GetString() == "GHSA-cs-0005");
            var i5 = f5.GetProperty("installations")[0];
            if (i5.GetProperty("status").GetString() != "unclassified" || !i5.GetProperty("reason").GetString()!.Contains("fixedIn 2.2.0-rc not a plain numeric pin"))
                throw new Exception("A2 reason must survive per-advisory: " + i5.GetRawText());
            var gap = shared.GetProperty("findings").EnumerateArray().First(f2 => f2.GetProperty("advisoryId").GetString() == "GHSA-gap-0008");
            if (gap.GetProperty("severity").GetString() != "export-gap" || !gap.GetProperty("installations")[0].GetProperty("reason").GetString()!.Contains("export gap"))
                throw new Exception("export-gap entry must render unclassified with the gap reason");
            var ser = pkgs["Serilog"];
            var f2s = ser.GetProperty("findings").EnumerateArray().First(f3 => f3.GetProperty("advisoryId").GetString() == "GHSA-sl-0002");
            var beta = f2s.GetProperty("installations").EnumerateArray().First(i6 => i6.GetProperty("version").GetString() == "3.1.1-beta");
            if (beta.GetProperty("status").GetString() != "affected") throw new Exception("verbatim-prerelease tier must match its listed entry");
            var pad = f2s.GetProperty("installations").EnumerateArray().First(i6 => i6.GetProperty("version").GetString() == "12.0.3");
            if (pad.GetProperty("status").GetString() != "affected") throw new Exception("padding tier must match 12.0.3 vs listed 12.0.3.0");
            // validation battery (exit 5 family + missing file exit 1 + collapse)
            string Adv(string name, string content) { var pth = Path.Combine(Path.GetTempPath(), "ua-a24-" + Guid.NewGuid().ToString("N")[..8], name); Directory.CreateDirectory(Path.GetDirectoryName(pth)!); File.WriteAllText(pth, content); return pth; }
            if (Audit.Run(fa, Adv("v1.json", "{\"schemaVersion\":\"advisory-versions.v0\",\"source\":\"operator-provided\",\"advisories\":[]}")).Item2 != 5) throw new Exception("schemaVersion mismatch must exit 5");
            if (Audit.Run(fa, Adv("v2.json", "{\"schemaVersion\":\"advisory-versions.v1\",\"source\":\"weird\",\"advisories\":[]}")).Item2 != 5) throw new Exception("bad source must exit 5");
            if (Audit.Run(fa, Adv("v3.json", "{\"schemaVersion\":\"advisory-versions.v1\",\"source\":\"operator-provided\",\"advisories\":[{\"advisoryId\":\"X\",\"packageId\":\"Y\"}]}")).Item2 != 5) throw new Exception("neither-usable must exit 5");
            if (Audit.Run(fa, Adv("v4.json", "{\"schemaVersion\":\"advisory-versions.v1\",\"source\":\"operator-provided\",\"advisories\":[{\"advisoryId\":\"X\",\"packageId\":\"Y\",\"fixedIn\":\"1.0.0\",\"severity\":\"h\"},{\"advisoryId\":\"X\",\"packageId\":\"Y\",\"fixedIn\":\"2.0.0\",\"severity\":\"h\"}]}")).Item2 != 5) throw new Exception("contradictory duplicate must exit 5");
            var (dupCanon, dupRc) = Audit.Run(fa, Adv("v5.json", "{\"schemaVersion\":\"advisory-versions.v1\",\"source\":\"operator-provided\",\"advisories\":[{\"advisoryId\":\"X\",\"packageId\":\"No.Such.Pkg\",\"fixedIn\":\"1.0.0\"},{\"advisoryId\":\"X\",\"packageId\":\"No.Such.Pkg\",\"fixedIn\":\"1.0.0\"}]}"));
            if (dupRc != 0 || JsonDocument.Parse(dupCanon!).RootElement.GetProperty("advisories").GetProperty("advisoryCount").GetInt32() != 1)
                throw new Exception("identical duplicates must collapse to advisoryCount 1");
            if (Audit.Run(fa, fa + "-absent.json").Item2 != 1) throw new Exception("missing advisory file must exit 1");
            var ecoSkip = Adv("v6.json", "{\"schemaVersion\":\"advisory-versions.v1\",\"source\":\"osv-export\",\"advisories\":[{\"advisoryId\":\"N\",\"packageId\":\"Left.Pad\",\"ecosystem\":\"npm\",\"fixedIn\":\"1.0.0\"}]}");
            var (ecoCanon, ecoRc) = Audit.Run(fa, ecoSkip);
            if (ecoRc != 0 || JsonDocument.Parse(ecoCanon!).RootElement.GetProperty("advisories").GetProperty("consideredCount").GetInt32() != 0
                || JsonDocument.Parse(ecoCanon!).RootElement.GetProperty("advisories").GetProperty("advisoryCount").GetInt32() != 1)
                throw new Exception("non-nuget rows must skip VISIBLY: consideredCount 0 while advisoryCount keeps the file total (1)");
            // CompareCore parity (the fixedIn path): structural
            foreach (var (inst, fix, want) in new[] { ("13.0.3", "13.0.3.0", "not-affected"), ("12.0.3", "13.0.3", "affected"), ("14.0.0", "13.0.3", "not-affected"), ("13.0.3-beta", "13.0.3", null) })
            {
                var cmp = Apply.CompareCore(inst, fix);
                var got = cmp switch { < 0 => "affected", >= 0 => "not-affected", _ => "unclassified" };
                if (got != (want ?? "unclassified")) throw new Exception($"parity shape {inst} vs {fix}");
            }
            Console.WriteLine("ok   audit-golden (F-audit bytes; arithmetic table; tiers; reasons; anomaly; export-gap; validation; parity)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL audit-golden: {ex.Message}"); }

        // SPEC-025: ua export-campaign — the manifest + wave packets
        try
        {
            var ecDir = Path.Combine(Path.GetTempPath(), "ua-m25-" + Guid.NewGuid().ToString("N")[..8]);
            var ecRc = Main(new[] { "export-campaign", Path.Combine(fixturesRoot, "F-case"), "--out", ecDir });
            if (ecRc != 0) throw new Exception($"export-campaign exited {ecRc}");
            var files = Directory.GetFiles(ecDir).Select(Path.GetFileName).OrderBy(f => f).ToList();
            if (!files.SequenceEqual(new[] { "campaign-manifest.v1.json", "wave-1.json" })) throw new Exception("unexpected output set: " + string.Join(",", files));
            var mText = File.ReadAllText(Path.Combine(ecDir, "campaign-manifest.v1.json"));
            var m = JsonDocument.Parse(mText).RootElement;
            if (m.GetProperty("schemaVersion").GetString() != "campaign-manifest.v1") throw new Exception("schemaVersion");
            if (!m.GetProperty("campaignId").GetString()!.StartsWith("ua-NEWTONSOFT.JSON-12.0.3-to-13.0.3-")) throw new Exception("campaignId prefix");
            if (m.GetProperty("campaignId").GetString()!.Length < 70) throw new Exception("campaignId must carry the full digest");
            if (string.IsNullOrEmpty(m.GetProperty("generator").GetString())) throw new Exception("generator required");
            // wave file == export-packet bytes; the manifest row matches the packet
            var waveText = File.ReadAllText(Path.Combine(ecDir, "wave-1.json"));
            if (waveText != Packet.Run(Path.Combine(fixturesRoot, "F-case"), 1).Item1) throw new Exception("wave file differs from export-packet output");
            var pkt = JsonDocument.Parse(waveText).RootElement;
            var row = m.GetProperty("packets").GetProperty("wave-1");
            if (row.GetProperty("packetId").GetString() != pkt.GetProperty("packetId").GetString()
                || row.GetProperty("digest").GetString() != pkt.GetProperty("digest").GetProperty("value").GetString())
                throw new Exception("manifest row does not match the packet");
            // the envelope digest verifies through the independent round-trip path (domain-generalized)
            if (!Packet.VerifyDigest(mText, "io.ua.campaign-manifest.v1")) throw new Exception("manifest digest must verify");
            // embedded schema pins == committed copies
            var pinObj = m.GetProperty("profile").GetProperty("hacpSchemaSha256");
            foreach (var pin in pinObj.EnumerateObject())
            {
                var committed = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(fixturesRoot, "..", "docs", "contracts", "hacp", pin.Name)))).ToLowerInvariant();
                if (pin.Value.GetString() != committed) throw new Exception($"embedded pin drift for {pin.Name}");
            }
            // determinism
            var ecDir2 = Path.Combine(Path.GetTempPath(), "ua-m25-" + Guid.NewGuid().ToString("N")[..8]);
            Main(new[] { "export-campaign", Path.Combine(fixturesRoot, "F-case"), "--out", ecDir2 });
            if (File.ReadAllText(Path.Combine(ecDir2, "campaign-manifest.v1.json")) != mText) throw new Exception("manifest not deterministic");
            // THE REPLAN SCENARIO (the pinned mutation): flip caseB's ownership team — same packetId,
            // changed digest + changed inputSha256 + changed planSha256 + unchanged campaignId prefix
            var scratch = Path.Combine(Path.GetTempPath(), "ua-m25r-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(fixturesRoot, "F-case"), scratch);
            var owPath = Path.Combine(scratch, "input", "ownership.v0.json");
            var owNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(owPath))!;
            foreach (var e2 in owNode["ownerships"]!.AsArray()) if (e2!["repo"]!.GetValue<string>() == "caseB") e2["team"] = "team-b";
            File.WriteAllText(owPath, owNode.ToJsonString());
            var ecDir3 = Path.Combine(Path.GetTempPath(), "ua-m25-" + Guid.NewGuid().ToString("N")[..8]);
            Main(new[] { "export-campaign", scratch, "--out", ecDir3 });
            var m2Text = File.ReadAllText(Path.Combine(ecDir3, "campaign-manifest.v1.json"));
            var m2 = JsonDocument.Parse(m2Text).RootElement;
            var row2 = m2.GetProperty("packets").GetProperty("wave-1");
            var wave2 = File.ReadAllText(Path.Combine(ecDir3, "wave-1.json"));
            var pkt2 = JsonDocument.Parse(wave2).RootElement;
            if (row2.GetProperty("packetId").GetString() != pkt.GetProperty("packetId").GetString())
                throw new Exception("the replan keeps the SAME packetId (tuple+wave unchanged)");
            if (row2.GetProperty("digest").GetString() == row.GetProperty("digest").GetString())
                throw new Exception("the replan MUST change the packet digest (evidence changed)");
            if (m2.GetProperty("estate").GetProperty("inputSha256").GetProperty("ownership.v0.json").GetString()
                == m.GetProperty("estate").GetProperty("inputSha256").GetProperty("ownership.v0.json").GetString())
                throw new Exception("the replan MUST change inputSha256[ownership]");
            if (m2.GetProperty("estate").GetProperty("planSha256").GetString() == m.GetProperty("estate").GetProperty("planSha256").GetString())
                throw new Exception("the replan MUST change planSha256");
            if (m2.GetProperty("campaignId").GetString() != m.GetProperty("campaignId").GetString())
                throw new Exception("campaignId: same estate (repos unchanged) so the SAME id — the revision lives in the digests, not the id");
            if (!pkt2.GetProperty("expectedEvidence").EnumerateArray().Any(e => e.GetString()!.Contains("external-request-await")))
                throw new Exception("the external ownership flip must surface in expectedEvidence");
            // stray-file refusal (top level AND nested — a subdir can neither bypass nor hide; PR12 Baz)
            File.WriteAllText(Path.Combine(scratch, "input", "stray.notes"), "junk");
            if (Main(new[] { "export-campaign", scratch, "--out", Path.Combine(Path.GetTempPath(), "ua-m25x-" + Guid.NewGuid().ToString("N")[..8]) }) != 3)
                throw new Exception("a stray input file must be a typed refusal (exit 3)");
            File.Delete(Path.Combine(scratch, "input", "stray.notes"));
            Directory.CreateDirectory(Path.Combine(scratch, "input", "subdir"));
            File.WriteAllText(Path.Combine(scratch, "input", "subdir", "x.json"), "{}");
            if (Main(new[] { "export-campaign", scratch, "--out", Path.Combine(Path.GetTempPath(), "ua-m25n-" + Guid.NewGuid().ToString("N")[..8]) }) != 3)
                throw new Exception("a NESTED input file must be a typed refusal (exit 3)");
            Directory.Delete(Path.Combine(scratch, "input", "subdir"), true);
            // raw-byte hashing: same decoded text, different bytes (BOM) => different digests (PR12 Codex P1)
            {
                var bDir = Path.Combine(Path.GetTempPath(), "ua-m25b-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(fixturesRoot, "F-case"), bDir);
                var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(File.ReadAllBytes(Path.Combine(bDir, "input", "delta.json"))).ToArray();
                File.WriteAllBytes(Path.Combine(bDir, "input", "delta.json"), bom);
                var bOut = Path.Combine(Path.GetTempPath(), "ua-m25bo-" + Guid.NewGuid().ToString("N")[..8]);
                var rcB = Main(new[] { "export-campaign", bDir, "--out", bOut });
                if (rcB != 0) throw new Exception($"BOM-prefixed delta must still load (loader decodes), exited {rcB}");
                var bM = JsonDocument.Parse(File.ReadAllText(Path.Combine(bOut, "campaign-manifest.v1.json"))).RootElement;
                if (bM.GetProperty("estate").GetProperty("inputSha256").GetProperty("delta.json").GetString()
                    == m.GetProperty("estate").GetProperty("inputSha256").GetProperty("delta.json").GetString())
                    throw new Exception("BOM bytes must change the input digest (raw-byte hashing)");
                Directory.Delete(bDir, true); Directory.Delete(bOut, true);
            }
            // usage + bare flag
            if (Main(new[] { "export-campaign", Path.Combine(fixturesRoot, "F-case") }) != 1) throw new Exception("missing --out must exit 1");
            if (Main(new[] { "export-campaign", Path.Combine(fixturesRoot, "F-case"), "--out" }) != 1) throw new Exception("bare --out must exit 1");
            Directory.Delete(ecDir, true); Directory.Delete(ecDir2, true); Directory.Delete(ecDir3, true); Directory.Delete(scratch, true);
            Console.WriteLine("ok   campaign-manifest (bytes; envelope verify; embedded pins; replan same-id/changed-digest; stray refusal; usage)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL campaign-manifest: {ex.Message}"); }

        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL pkgcase-push-spelling-idempotency: {ex.Message}"); }

        // SPEC-025 (the registration rule): every fixture input is a known manifest input. The
        // regression (2026-12-18): the repo-frameworks channel shipped without its KnownInputs
        // entry, so export-campaign refused (exit 3) every fixture ingest had written since — while
        // the selftest stayed green, because its export-campaign case ran F-case, which does not
        // carry the file. Two guards: the regression itself (a real-ingest fixture that carries
        // the channel exports) and the class (no unregistered input anywhere in the corpus).
        try
        {
            var kiDir = Path.Combine(Path.GetTempPath(), "ua-m25ki-" + Guid.NewGuid().ToString("N")[..8]);
            var kiRc = Main(new[] { "export-campaign", Path.Combine(fixturesRoot, "F-ci"), "--out", kiDir });
            if (kiRc != 0) throw new Exception($"export-campaign must accept a fixture carrying repo-frameworks.v0.json (exited {kiRc})");
            var kiText = File.ReadAllText(Path.Combine(kiDir, "campaign-manifest.v1.json"));
            var ki = JsonDocument.Parse(kiText).RootElement;
            var fwBytes = File.ReadAllBytes(Path.Combine(fixturesRoot, "F-ci", "input", "repo-frameworks.v0.json"));
            var fwSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fwBytes)).ToLowerInvariant();
            var kiInputs = ki.GetProperty("estate").GetProperty("inputSha256");
            if (kiInputs.GetProperty("repo-frameworks.v0.json").GetString() != fwSha)
                throw new Exception("repo-frameworks.v0.json must be snapshotted at its RAW-BYTE sha256");
            if (kiInputs.EnumerateObject().Count() != Directory.GetFiles(Path.Combine(fixturesRoot, "F-ci", "input")).Length)
                throw new Exception("every input file of the fixture must appear in inputSha256");
            if (!Packet.VerifyDigest(kiText, "io.ua.campaign-manifest.v1")) throw new Exception("manifest digest must verify with the extra input");
            var kiPackets = ki.GetProperty("packets").EnumerateObject().Select(p => p.Name).ToList();
            if (kiPackets.Count == 0 || kiPackets.Any(p => !File.Exists(Path.Combine(kiDir, p + ".json"))))
                throw new Exception("every manifest packet row must have its wave file");
            Directory.Delete(kiDir, true);
            // the class guard: any top-level file under any fixture's input/ is a registered input.
            // (Two flag-passed truth files live beside the inputs in their fixtures — the drift feed
            // and the audit advisory file are COMMAND ARGUMENTS, never fixture state the loader reads.)
            string[] flagPassed = { "feed-versions.v1.json", "advisory-versions.v1.json" };
            foreach (var fixture in Directory.GetDirectories(fixturesRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                var inputDir = Path.Combine(fixture, "input");
                if (!Directory.Exists(inputDir)) continue;
                foreach (var file in Directory.GetFiles(inputDir))
                {
                    var name = Path.GetFileName(file);
                    if (!Manifest.KnownInputs.Contains(name) && !flagPassed.Contains(name))
                        throw new Exception($"{Path.GetFileName(fixture)}/input/{name} is not in Manifest.KnownInputs — export-campaign refuses this fixture; register a new input in the same change that introduces it");
                }
            }
            Console.WriteLine("ok   campaign-manifest-known-inputs (repo-frameworks.v0.json snapshotted at raw bytes; digest verifies; every corpus input registered)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL campaign-manifest-known-inputs: {ex.Message}"); }

        // SPEC-019: deps.json evidence + estate refresh + parallel scans
        try
        {
            var ad = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "deps-scans", "appdeps"));
            var side19 = Path.Combine(Path.GetTempPath(), "ua-d19-side-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(side19);
            File.WriteAllText(Path.Combine(side19, "producer.json"), "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[{\"packageId\":\"Serilog\"}],\"producers\":[]}");
            File.WriteAllText(Path.Combine(side19, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-a\",\"ownerships\":[{\"repo\":\"repo\",\"team\":\"team-a\"}]}");
            File.WriteAllText(Path.Combine(side19, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/x.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"d\",\"packageName\":\"Serilog\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"2.0.0\",\"newVersion\":\"3.0.0\"}]}");
            var out19 = Path.Combine(Path.GetTempPath(), "ua-d19-out-" + Guid.NewGuid().ToString("N")[..8]);
            if (Ingest.Run(new[] { ad }, out19,
                Path.Combine(side19, "producer.json"), Path.Combine(side19, "ownership.json"), Path.Combine(side19, "delta.json")) != 0) throw new Exception("appdeps ingest failed");
            // 19-1: deps.json facts NEVER become consumer facts (the csproj pin stays; nothing under bin/)
            var px19 = JsonDocument.Parse(File.ReadAllText(Path.Combine(out19, "input", "package-evidence.v0.json"))).RootElement;
            var facts19 = px19.GetProperty("facts").EnumerateArray().ToList();
            if (facts19.Any(f => f.GetProperty("path").GetString()!.Contains("bin/"))) throw new Exception("deps.json leaked into the consumer-fact path");
            if (facts19.Count != 1 || facts19[0].GetProperty("path").GetString() != "src/App/App.csproj") throw new Exception("the csproj declaration must be the only consumer fact");
            // v2 rows carry provenance + the verbatim full-form tfm; drift sees evidence "deps.json"
            var v219 = JsonDocument.Parse(File.ReadAllText(Path.Combine(out19, "input", "lockfile-rows.v2.json"))).RootElement;
            var row19 = v219.GetProperty("repos")[0].GetProperty("rows")[0];
            if (row19.GetProperty("tfm").GetString() != ".NETCoreApp,Version=v10.0") throw new Exception("tfm must stay verbatim (full target form)");
            if (row19.GetProperty("provenance").GetProperty("freshness").GetString() != "unknown") throw new Exception("upstream placeholder must pass through untouched");
            File.WriteAllText(Path.Combine(out19, "input", "build-freshness.v0.json"), "{\"schemaVersion\":\"build-freshness.v0\",\"repos\":[{\"repo\":\"repo\",\"freshness\":\"fresh\"}]}");
            File.WriteAllText(Path.Combine(side19, "feed.json"), "{\"schemaVersion\":\"feed-versions.v1\",\"source\":\"operator-provided\",\"packages\":[{\"packageId\":\"Newtonsoft.Json\",\"version\":\"13.0.3\"},{\"packageId\":\"Serilog\",\"version\":\"3.1.1\"}]}");
            var (_, driftCanon19b, rcD19b) = Drift.Run(out19, Path.Combine(side19, "feed.json"), null, null);
            if (rcD19b != 0 || driftCanon19b is null) throw new Exception("drift over deps.json rows failed");
            var inst19 = JsonDocument.Parse(driftCanon19b).RootElement.GetProperty("packages").EnumerateArray()
                .First(pp => pp.GetProperty("packageId").GetString() == "Newtonsoft.Json").GetProperty("installations")[0];
            if (inst19.GetProperty("evidence").GetString() != "deps.json") throw new Exception("drift must label deps.json installations");
            if (inst19.GetProperty("status").GetString() != "current") throw new Exception("13.0.3 vs 13.0.3 must be current");
            Console.WriteLine("ok   deps-real-e2e (real tracemap bytes: consumer-path exclusion, provenance rows, verbatim tfm, drift evidence)"); pass++;
            Directory.Delete(out19, true); Directory.Delete(side19, true);
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL deps-real-e2e: {ex.Message}"); }

        // SPEC-019 §5: freshness gating (fresh ⇒ not-allowed + Q1; stale ⇒ unknown two-sided; absent ⇒ conservative)
        try
        {
            var fd19 = Path.Combine(fixturesRoot, "F-deps");
            var plan19 = LoadEngine(fd19).BuildPlan();
            var r19 = plan19.Repos.First(r => r.Repo == "repo");
            if (r19.Classification != "not-affected" || !r19.Reasons[0].Contains("closure evidenced by build output (deps.json), freshness: fresh"))
                throw new Exception($"fresh deps.json closure must prove not-affected with Q1: {r19.Reasons[0]}");
            var mixed19 = Path.Combine(fixturesRoot, "F-deps-mixed");
            var planM19 = LoadEngine(mixed19).BuildPlan();
            var rM19 = planM19.Repos.First(r => r.Repo == "repo");
            if (rM19.Classification != "not-affected" || !rM19.Reasons[0].Contains("lockfile closure (Newtonsoft.Json direct) and build-resolved closure"))
                throw new Exception("mixed closure must name both evidence kinds");
            if (!planM19.Uncertainty.Findings!.Any(f => f.Subject == "repo version disagreement: Newtonsoft.Json")) throw new Exception("lockfile-vs-deps.json divergence must fire T10");
            foreach (var (mode19, want19) in new[] { ("stale", "build evidence stale: deps.json closure is not verified for the current commit"), ("none", "classification unknown") })
            {
                var sc19 = Path.Combine(Path.GetTempPath(), "ua-d19g-" + mode19 + "-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(fd19, sc19);
                File.WriteAllText(Path.Combine(sc19, "input", "build-freshness.v0.json"),
                    $"{{\"schemaVersion\":\"build-freshness.v0\",\"repos\":[{{\"repo\":\"repo\",\"freshness\":\"{mode19}\"}}]}}");
                var p19 = LoadEngine(sc19).BuildPlan();
                var rr19 = p19.Repos.First(r => r.Repo == "repo");
                if (rr19.Classification != "unknown") throw new Exception($"{mode19}: stale/absent build closure must not prove not-affected (got {rr19.Classification})");
                if (!rr19.Reasons.Any(x => x.Contains(want19) || (mode19 == "none" && x.Contains("never not-affected")))) throw new Exception($"{mode19}: reason wrong: {string.Join(" | ", rr19.Reasons)}");
                Directory.Delete(sc19, true);
            }
            // Codex P1 (PR4 r1): a STALE deps.json row carrying the TARGET must classify unknown, never
            // schedule rule-c work and never throw on the filtered provable set
            var scT19 = Path.Combine(Path.GetTempPath(), "ua-d19t-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fd19, scT19);
            var pxT19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scT19, "input", "package-evidence.v0.json")))!;
            pxT19["facts"] = new System.Text.Json.Nodes.JsonArray(); // isolate rule-c: no csproj declaration, deps.json rows only
            File.WriteAllText(Path.Combine(scT19, "input", "package-evidence.v0.json"), pxT19.ToJsonString());
            var dT19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scT19, "input", "delta.json")))!;
            dT19["changes"]![0]!["packageName"] = "Newtonsoft.Json"; dT19["changes"]![0]!["oldVersion"] = "13.0.3"; dT19["changes"]![0]!["newVersion"] = "14.0.0";
            File.WriteAllText(Path.Combine(scT19, "input", "delta.json"), dT19.ToJsonString());
            File.WriteAllText(Path.Combine(scT19, "input", "build-freshness.v0.json"), "{\"schemaVersion\":\"build-freshness.v0\",\"repos\":[{\"repo\":\"repo\",\"freshness\":\"stale\"}]}");
            var planT19 = LoadEngine(scT19).BuildPlan();
            var rT19 = planT19.Repos.First(r => r.Repo == "repo");
            if (rT19.Classification != "unknown" || planT19.Waves.SelectMany(w => w.ReleaseUnits).Any(u => u.Repo == "repo"))
                throw new Exception($"stale target row: {rT19.Classification} + scheduled — must be unknown, never scheduled, never a crash");
            Directory.Delete(scT19, true);
            // C17 (PR4 r5): a stale deps.json row mentioning the target must NOT demote a repo whose
            // independent lockfile closure proves cleanliness (spec 19-5: lockfile stands; stale demotes build-only)
            var scL19 = Path.Combine(Path.GetTempPath(), "ua-d19l-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(mixed19, scL19);
            var pxL19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scL19, "input", "package-evidence.v0.json")))!;
            pxL19["facts"] = new System.Text.Json.Nodes.JsonArray(); // isolate closure semantics: no consumer declarations, rows only
            File.WriteAllText(Path.Combine(scL19, "input", "package-evidence.v0.json"), pxL19.ToJsonString());
            var dLock19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scL19, "input", "delta.json")))!;
            dLock19["changes"]![0]!["packageName"] = "Serilog";
            File.WriteAllText(Path.Combine(scL19, "input", "delta.json"), dLock19.ToJsonString());
            // mixed19's repo: lockfile row Newtonsoft 12.0.3 + deps.json row 13.0.3; make deps STALE, delta targets Newtonsoft
            var v2L19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scL19, "input", "lockfile-rows.v2.json")))!;
            foreach (var row in v2L19["repos"]![0]!["rows"]!.AsArray())
                if (row!["provenance"] is not null) row["packageId"] = "Newtonsoft.Json"; // ensure the deps row names the target (it already does; explicit)
            File.WriteAllText(Path.Combine(scL19, "input", "lockfile-rows.v2.json"), v2L19.ToJsonString());
            File.WriteAllText(Path.Combine(scL19, "input", "build-freshness.v0.json"), "{\"schemaVersion\":\"build-freshness.v0\",\"repos\":[{\"repo\":\"repo\",\"freshness\":\"stale\"}]}");
            var dNL19 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scL19, "input", "delta.json")))!;
            dNL19["changes"]![0]!["packageName"] = "Newtonsoft.Json"; dNL19["changes"]![0]!["oldVersion"] = "12.0.3"; dNL19["changes"]![0]!["newVersion"] = "13.0.3";
            File.WriteAllText(Path.Combine(scL19, "input", "delta.json"), dNL19.ToJsonString());
            // (a lockfile row naming the target with a direct relation is rule-c affected — expected, not under test here)
            // now a target the LOCKFILE does not name but the STALE deps row does: lockfile closure must stand
            var v2L19b = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(scL19, "input", "lockfile-rows.v2.json")))!;
            foreach (var row in v2L19b["repos"]![0]!["rows"]!.AsArray())
                if (row!["provenance"] is null) row["packageId"] = "Serilog"; // lockfile names Serilog (not the target)
            File.WriteAllText(Path.Combine(scL19, "input", "lockfile-rows.v2.json"), v2L19b.ToJsonString());
            var pL19b = LoadEngine(scL19).BuildPlan();
            var rL19b = pL19b.Repos.First(r => r.Repo == "repo");
            if (rL19b.Classification != "not-affected") throw new Exception($"independent lockfile closure must stand despite the stale deps row naming the target — got {rL19b.Classification}: {string.Join(" | ", rL19b.Reasons)}");
            Directory.Delete(scL19, true);
            var scAbs19 = Path.Combine(Path.GetTempPath(), "ua-d19a-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(fd19, scAbs19);
            File.Delete(Path.Combine(scAbs19, "input", "build-freshness.v0.json"));
            var pAbs19 = LoadEngine(scAbs19).BuildPlan();
            if (pAbs19.Repos.First(r => r.Repo == "repo").Classification != "unknown") throw new Exception("absent freshness file must be conservative");
            File.WriteAllText(Path.Combine(scAbs19, "input", "build-freshness.v0.json"), "{\"schemaVersion\":\"build-freshness.v0\",\"repos\":[{\"repo\":\"repo\",\"freshness\":\"bogus\"}]}");
            try { LoadEngine(scAbs19).BuildPlan(); throw new Exception("bad freshness value must refuse at load"); }
            catch (UaException ex19) { if (!ex19.Message.Contains("not in fresh|stale|none|fresh-by-build")) throw new Exception("wrong refusal message"); }
            Directory.Delete(scAbs19, true);
            Console.WriteLine("ok   deps-freshness-gating (Q1 fresh; stale two-sided; absent conservative; mixed names both)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL deps-freshness-gating: {ex.Message}"); }

        // SPEC-019 §3.1 + §6: --update-checkouts rescue; fingerprint cache; indexDepsJson toggle
        try
        {
            var root20 = Path.Combine(Path.GetTempPath(), "ua-d19r-" + Guid.NewGuid().ToString("N")[..8]);
            var out20 = Path.Combine(Path.GetTempPath(), "ua-d19r-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(root20, "repos"));
            var alpha20 = EstateRepo(root20, "alpha");
            // behind + dirty: rescue branch + commit, then trunk
            File.WriteAllText(Path.Combine(alpha20, "stray.txt"), "wip");
            Push.Git(alpha20, "commit -qm ahead --allow-empty", out _, out _);
            Push.Git(alpha20, "push -q origin main", out _, out _);
            Push.Git(alpha20, "reset -q --hard HEAD~1", out _, out _);
            if (ScanEstate.Run(Path.Combine(root20, "repos"), out20, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                updateCheckouts: true) != 0) throw new Exception("update-checkouts run failed");
            Push.Git(alpha20, "branch --list ua/rescue-*", out var rescue20, out _);
            if (rescue20.Trim().Length == 0) throw new Exception("rescue branch not created");
            Push.Git(alpha20, "rev-parse main", out var local20, out _);
            Push.Git(alpha20, "rev-parse origin/main", out var remote20, out _);
            if (local20.Trim() != remote20.Trim()) throw new Exception("trunk not fast-forwarded");
            // local-ahead: refuses, never merges
            Push.Git(alpha20, "commit -qm localwork --allow-empty", out _, out _);
            var out20b = Path.Combine(Path.GetTempPath(), "ua-d19r-out2-" + Guid.NewGuid().ToString("N")[..8]);
            if (ScanEstate.Run(Path.Combine(root20, "repos"), out20b, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                updateCheckouts: true) != 1) throw new Exception("local-ahead estate (single repo) must exit 1");
            using (var m20 = SEManifest(out20b))
                if (!m20.RootElement.GetProperty("repos")[0].GetProperty("reason").GetString()!.Contains("local commits ahead"))
                    throw new Exception("local-ahead must refuse-with-reason, never merge");
            // fingerprint cache: rebuild (fake bin deps.json, mtime bump) with same HEAD => exactly that repo rescans
            Push.Git(alpha20, "reset -q --hard origin/main", out _, out _);
            var out20c = Path.Combine(Path.GetTempPath(), "ua-d19r-out3-" + Guid.NewGuid().ToString("N")[..8]);
            int Count20(ScanEstate.ScanRequest r) => StubScanner(r);
            if (ScanEstate.Run(Path.Combine(root20, "repos"), out20c, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count20,
                indexDepsJson: true) != 0) throw new Exception("indexDepsJson seed failed"); // no bin/ => fingerprint null, freshness none
            var calls20 = 0;
            int Count20b(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls20); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root20, "repos"), out20c, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count20b,
                indexDepsJson: true) != 0) throw new Exception("rerun failed");
            if (calls20 != 0) throw new Exception("no-change rerun must reuse");
            var fakeBin = Path.Combine(alpha20, "bin", "Release", "net10.0");
            Directory.CreateDirectory(fakeBin);
            File.WriteAllText(Path.Combine(fakeBin, "alpha.deps.json"), "{}");
            File.WriteAllText(Path.Combine(alpha20, ".git", "info", "exclude"), "bin/\n"); // real repos ignore bin/ — an untracked build dir is not dirt
            System.Threading.Thread.Sleep(20); // distinct mtime
            var calls20c = 0;
            int Count20c(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls20c); return StubScanner(r); }
                        if (ScanEstate.Run(Path.Combine(root20, "repos"), out20c, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count20c,
                indexDepsJson: true) != 0) throw new Exception("post-bin run failed");
            if (calls20c != 1) throw new Exception($"new build output must change the fingerprint and force a rescan (calls={calls20c})");
            var output20 = Path.Combine(fakeBin, "alpha.deps.json");
            var stamp20 = File.GetLastWriteTimeUtc(output20);
            void CheckDeps20(int expectedCalls)
            {
                calls20c = 0;
                if (ScanEstate.Run(Path.Combine(root20, "repos"), out20c, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count20c,
                    indexDepsJson: true) != 0 || calls20c != expectedCalls)
                    throw new Exception($"same-stat manifest: expected {expectedCalls} scans, got {calls20c}");
                using var result20 = SEManifest(out20c);
                if (result20.RootElement.GetProperty("repos")[0].GetProperty("buildFreshness").GetString() != "stale")
                    throw new Exception("mtime after HEAD cannot establish build revision");
            }
            CheckDeps20(0);
            File.WriteAllText(output20, "[]");
            File.SetLastWriteTimeUtc(output20, stamp20);
            CheckDeps20(1);
            CheckDeps20(0);
            var calls20d = 0;
            int Count20d(ScanEstate.ScanRequest r) { System.Threading.Interlocked.Increment(ref calls20d); return StubScanner(r); }
            if (ScanEstate.Run(Path.Combine(root20, "repos"), out20c, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", Count20d,
                indexDepsJson: false) != 0) throw new Exception("toggle run failed");
            if (calls20d != 1) throw new Exception("toggling --index-deps-json must rescan (scan condition)");
            ForceDelete(root20); ForceDelete(out20); ForceDelete(out20b); ForceDelete(out20c);
            Console.WriteLine("ok   estate-refresh-cache (rescue+ff; local-ahead refuses; fingerprint + condition toggles)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL estate-refresh-cache: {ex.Message}"); }

        // SPEC-019 §3.2: worktree mode — checkout untouched, namespace isolation, foreign survivors, parallel determinism
        try
        {
            var root21 = Path.Combine(Path.GetTempPath(), "ua-d19w-" + Guid.NewGuid().ToString("N")[..8]);
            var out21 = Path.Combine(Path.GetTempPath(), "ua-d19w-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(root21, "repos"));
            var beta21 = EstateRepo(root21, "beta");
            File.WriteAllText(Path.Combine(beta21, "stray.txt"), "wip"); // dirty + behind: no problem in worktree mode
            Push.Git(beta21, "commit -qm ahead --allow-empty", out _, out _);
            Push.Git(beta21, "push -q origin main", out _, out _);
            Push.Git(beta21, "reset -q --hard HEAD~1", out _, out _);
            Push.Git(beta21, "rev-parse HEAD", out var headBefore21, out _);
            Push.Git(beta21, "status --porcelain", out var statusBefore21, out _);
            Push.Git(beta21, "rev-parse --abbrev-ref HEAD", out var branchBefore21, out _);
            var wtRoot21 = Path.Combine(root21, "shared-worktrees");
            // a foreign worktree beside our namespace must SURVIVE
            var foreign21 = Path.Combine(wtRoot21, "codex-session-1");
            Directory.CreateDirectory(foreign21);
            File.WriteAllText(Path.Combine(foreign21, "session.txt"), "an agent lives here");
            if (ScanEstate.Run(Path.Combine(root21, "repos"), out21, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                worktreeMode: true, worktreeRoot: wtRoot21) != 0) throw new Exception("worktree run failed");
            Push.Git(beta21, "rev-parse HEAD", out var headAfter21, out _);
            Push.Git(beta21, "status --porcelain", out var statusAfter21, out _);
            Push.Git(beta21, "rev-parse --abbrev-ref HEAD", out var branchAfter21, out _);
            if (headAfter21.Trim() != headBefore21.Trim() || statusAfter21 != statusBefore21 || branchAfter21.Trim() != branchBefore21.Trim())
                throw new Exception("operator checkout was touched (HEAD/branch/status must be byte-identical)");
            if (!File.Exists(Path.Combine(foreign21, "session.txt"))) throw new Exception("foreign worktree did not survive the run");
            var uaNs21 = Path.Combine(wtRoot21, "ua");
            if (Directory.Exists(uaNs21) && Directory.GetDirectories(uaNs21).Length > 0) throw new Exception("worktree satellites not cleaned up");
            using (var m21 = SEManifest(out21))
                if (m21.RootElement.GetProperty("repos")[0].GetProperty("status").GetString() != "scanned") throw new Exception("worktree scan must succeed for a behind+dirty checkout");
            // parallel determinism: two repos, N=4 == sequential bytes
            EstateRepo(root21, "alpha");
            var outSeq = Path.Combine(Path.GetTempPath(), "ua-d19w-seq-" + Guid.NewGuid().ToString("N")[..8]);
            var outPar = Path.Combine(Path.GetTempPath(), "ua-d19w-par-" + Guid.NewGuid().ToString("N")[..8]);
            // clean beta's behind state for a comparable run: worktree mode ignores it anyway; alpha is fresh
            if (ScanEstate.Run(Path.Combine(root21, "repos"), outSeq, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                worktreeMode: true, worktreeRoot: wtRoot21, parallel: 1) != 0) throw new Exception("sequential run failed");
            if (ScanEstate.Run(Path.Combine(root21, "repos"), outPar, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                worktreeMode: true, worktreeRoot: wtRoot21, parallel: 4) != 0) throw new Exception("parallel run failed");
            if (File.ReadAllText(Path.Combine(outSeq, "scan-estate.v1.json")) != File.ReadAllText(Path.Combine(outPar, "scan-estate.v1.json")))
                throw new Exception("manifest bytes depend on --parallel");
            if (File.ReadAllText(Path.Combine(outSeq, "plan.json")) != File.ReadAllText(Path.Combine(outPar, "plan.json")))
                throw new Exception("plan bytes depend on --parallel");
            // trunk override + invalid parallel
            if (ScanEstate.Run(Path.Combine(root21, "repos"), outPar, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                worktreeMode: true, worktreeRoot: wtRoot21, trunkOverride: "nosuchbranch", parallel: 4) != 1) throw new Exception("missing --trunk branch must exit 1 (all repos skipped)");
            if (ScanEstate.Run(Path.Combine(root21, "repos"), outPar, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner, parallel: 0) != 1
                || ScanEstate.Run(Path.Combine(root21, "repos"), outPar, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner, parallel: 99) != 1)
                throw new Exception("--parallel bounds must be typed errors");
            if (ScanEstate.Run(Path.Combine(root21, "repos"), outPar, null, null, "team-a", false, Array.Empty<string>(), "P", "1", "2", StubScanner,
                updateCheckouts: true, worktreeMode: true) != 1) throw new Exception("both refresh modes must refuse");
            ForceDelete(root21); ForceDelete(out21); ForceDelete(outSeq); ForceDelete(outPar);
            Console.WriteLine("ok   estate-worktree-parallel (checkout untouched; namespace isolation; foreign survives; N-independent bytes)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL estate-worktree-parallel: {ex.Message}"); }

        // pinned artifact escaping: JavaScriptEncoder.Default is runtime-versioned (a newer .NET
        // stopped escaping the backtick and byte-compares/goldens/inputSha256 drifted between SDK
        // bands — first seen on a real Windows work machine, 2026-10-19). StableJsonEncoder pins
        // the table; this case fails if the pin ever drifts from the committed-artifact table.
        try
        {
            var encOpts = new JsonSerializerOptions { Encoder = StableJsonEncoder.Instance };
            var enc = JsonSerializer.Serialize("a`b&c'd+e<f>g\"h\\i\njé😀", encOpts);
            var encExpected = "\"a\\u0060b\\u0026c\\u0027d\\u002Be\\u003Cf\\u003Eg\\\"h\\\\i\\nj\\u00E9\\uD83D\\uDE00\"";
            if (enc != encExpected) throw new Exception($"pinned table drifted: {enc}");
            if (enc.Contains('`') || enc.Contains('&') || enc.Contains('<') || enc.Contains('é'))
                throw new Exception("pinned table let an escapable char through raw");
            // the escape covers the whole run, not just the trigger char: ", \ and controls inside
            // an encoder-invoked value must render exactly as the writer's own style would
            var roundTrip = JsonSerializer.Deserialize<string>(enc);
            if (roundTrip != "a`b&c'd+e<f>g\"h\\i\njé😀") throw new Exception("pinned escaping is not round-trip clean");
            Console.WriteLine("ok   stable-json-encoder (artifact escape table pinned across runtimes)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL stable-json-encoder: {ex.Message}"); }

        // working-tree EOL guard: a CRLF checkout (core.autocrlf=true on Windows) converts unpinned
        // text files and silently breaks byte-exact apply goldens (seen on a real work machine: apply-F13).
        // Checks tracked files (the checkout); falls back to a walk that skips build-output dirs when no git.
        try
        {
            var crlf = new List<string>();
            var roots = new[] { fixturesRoot, Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest")) };
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in SelfTestTreeFiles(root))
                    if (File.ReadAllText(f).Contains('\r')) crlf.Add(f);
            }
            if (crlf.Count > 0)
            {
                var sample = string.Join(", ", crlf.Take(3).Select(Path.GetFileName)) + (crlf.Count > 3 ? $" (+{crlf.Count - 3} more)" : "");
                throw new Exception($"{sample}: CRLF in working tree — a CRLF checkout (git core.autocrlf) breaks byte-exact goldens; fix: git config core.autocrlf false; git rm -r --cached .; git reset --hard");
            }
            Console.WriteLine("ok   crlf-guard (fixtures + testdata working tree is LF-clean)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL crlf-guard: {ex.Message}"); }

        // ---- the upgrade-plan layer: pegs + the compatibility cache (docs/UPGRADE-PLAN-DESIGN.md) ----
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-upgradeplan-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var pegsDir = Path.Combine(root, "pegs"); Directory.CreateDirectory(pegsDir);
            File.WriteAllText(Path.Combine(pegsDir, "master.json"),
                "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[{\"packageName\":\"Contoso.Tracking\",\"kind\":\"maxExclusive\",\"version\":\"4.20.0\",\"note\":\"no telemetry\"},{\"packageName\":\"UASamples.Messaging\",\"kind\":\"forceMax\",\"version\":\"15.0.0\"},{\"packageName\":\"Contoso.Paid\",\"kind\":\"exact\",\"version\":\"6.5.0\"}]}");
            File.WriteAllText(Path.Combine(pegsDir, "estate.json"),
                "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[{\"packageName\":\"Contoso.Tracking\",\"kind\":\"maxExclusive\",\"version\":\"4.19.2\"}]}");
            var merged = Pegs.Merge(Pegs.Load(Path.Combine(pegsDir, "master.json")), Pegs.Load(Path.Combine(pegsDir, "estate.json")));
            var tracking = merged.ByPackage["Contoso.Tracking"];
            if (tracking.BoundKind != "maxExclusive" || tracking.BoundVersion != "4.19.2")
                throw new Exception($"estate must tighten the master ceiling (got {tracking.BoundKind} {tracking.BoundVersion})");
            var paid = merged.ByPackage["Contoso.Paid"];
            if (paid.BoundKind != "exact" || paid.BoundVersion != "6.5.0") throw new Exception("master exact peg must pass through untouched");
            var messaging = merged.ByPackage["UASamples.Messaging"];
            if (messaging.FloorVersion != "15.0.0" || messaging.BoundKind is not null) throw new Exception("forceMax resolves as a floor, not a bound");
            File.WriteAllText(Path.Combine(pegsDir, "loose.json"),
                "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[{\"packageName\":\"Contoso.Tracking\",\"kind\":\"maxExclusive\",\"version\":\"4.25.0\"}]}");
            var loosened = false;
            try { Pegs.Merge(Pegs.Load(Path.Combine(pegsDir, "master.json")), Pegs.Load(Path.Combine(pegsDir, "loose.json"))); }
            catch (InvalidDataException ex) { loosened = ex.Message.Contains("LOOSEN"); }
            if (!loosened) throw new Exception("an estate peg above the master ceiling must be a typed LOOSEN refusal");
            File.WriteAllText(Path.Combine(pegsDir, "at-ceiling.json"),
                "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[{\"packageName\":\"Contoso.Tracking\",\"kind\":\"exact\",\"version\":\"4.19.2\"}]}");
            var atCeiling = Pegs.Merge(Pegs.Load(Path.Combine(pegsDir, "master.json")), Pegs.Load(Path.Combine(pegsDir, "at-ceiling.json")));
            if (atCeiling.ByPackage["Contoso.Tracking"].BoundVersion != "4.19.2") throw new Exception("an exact peg at the ceiling must resolve");

            // the cache: per-TFM ceiling — the silent-TFM-bump defense in miniature
            var cacheDir = Path.Combine(root, "compat-cache"); Directory.CreateDirectory(cacheDir);
            var cache = new CompatCacheFile
            {
                Id = "UASamples.Component",
                TotalVersionsAvailable = 4,
                AllVersionsSimple = ["15.0.4", "15.0.3", "13.0.2", "13.0.1"],
                Versions =
                [
                    new CompatVersion { Version = "15.0.4", TargetFrameworks = ["net10.0"], IsLatestForMajor = true },
                    new CompatVersion { Version = "15.0.3", TargetFrameworks = ["net10.0"] },
                    new CompatVersion { Version = "13.0.2", TargetFrameworks = ["net8.0"], IsLatestForMajor = true },
                ],
            };
            Program.WriteArtifactFile(CompatCache.CachePath(cacheDir, "UASamples.Component"), JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }));
            var loaded = CompatCache.Load(cacheDir, "UASamples.Component") ?? throw new Exception("cache file must reload");
            var net8 = CompatCache.Ceiling(loaded, "net8.0", null, null);
            var net10 = CompatCache.Ceiling(loaded, "net10.0", null, null);
            if (net8 != "13.0.2" || net10 != "15.0.4")
                throw new Exception($"per-TFM ceiling wrong: net8={net8} (want 13.0.2), net10={net10} (want 15.0.4)");
            var pegged = CompatCache.Ceiling(loaded, "net10.0", Pegs.KindMaxExclusive, "15.0.4");
            if (pegged != "15.0.3") throw new Exception($"maxExclusive must exclude the bound version itself (got {pegged})");
            var hardCapped = CompatCache.Ceiling(loaded, "net10.0", Pegs.KindMaxExclusive, "15.0.3");
            if (hardCapped != "13.0.2") throw new Exception($"a bound drops every version at-or-above it, across majors (got {hardCapped})");
            var (allowedMax, floorBroken, _) = CompatCache.AllowedMax(loaded, "net8.0", new Pegs.Resolved("UASamples.Component", null, null, "15.0.0"));
            if (allowedMax != "13.0.2" || !floorBroken) throw new Exception($"a forceMax floor above the TFM ceiling must be a typed violation (got max={allowedMax}, broken={floorBroken})");
            var (stdMax, _, _) = CompatCache.AllowedMax(loaded, "net8.0", null);
            if (stdMax != "13.0.2") throw new Exception($"peg-less resolution is the plain ceiling (got {stdMax})");

            // discover-max: probe a folder of synthesized nupkgs (lib/** = the TFMs), then read the ceiling back
            var feedDir = Path.Combine(root, "nupkg-feed"); Directory.CreateDirectory(feedDir);
            foreach (var (version, tfms) in new[] { ("13.0.2", new[] { "net8.0" }), ("15.0.4", new[] { "net10.0" }) })
            {
                var nupkgPath = Path.Combine(feedDir, $"contoso.sample.{version}.nupkg");
                using (var zip = System.IO.Compression.ZipFile.Open(nupkgPath, System.IO.Compression.ZipArchiveMode.Create))
                    foreach (var tfm in tfms)
                    {
                        zip.CreateEntry($"lib/{tfm}/lib.dll");
                        zip.CreateEntry($"lib/{tfm}/contoso.sample.xml");
                    }
            }
            var probeCacheDir = Path.Combine(root, "probed-cache"); Directory.CreateDirectory(probeCacheDir);
            if (CompatCache.ProbeFolder(feedDir, probeCacheDir, null) != 0) throw new Exception("discover-max probe exited non-zero");
            var probed = CompatCache.Load(probeCacheDir, "Contoso.Sample") ?? throw new Exception("probed cache file missing");
            if (probed.TotalVersionsAvailable != 2 || probed.Versions.Count != 2) throw new Exception($"probe must inspect both versions (got {probed.Versions.Count}/{probed.TotalVersionsAvailable})");
            if (CompatCache.Ceiling(probed, "net8.0", null, null) != "13.0.2") throw new Exception("probed ceiling must respect the per-version TFMs from the zip lib/ folders");
            if (CompatCache.Ceiling(probed, "net10.0", null, null) != "15.0.4") throw new Exception("probed net10 ceiling wrong");
            // the in-use probe rule: a version the estate PINS (InUse via the join's stub) gets a
            // record even when it is not the latest of its major — and the stub's InUse survives
            File.WriteAllText(Path.Combine(probeCacheDir, "contoso.inuse.json"),
                "{\"id\":\"Contoso.InUse\",\"versionsInspected\":0,\"totalVersionsAvailable\":0,\"fetchedUtc\":\"2026-01-01T00:00:00Z\",\"allVersionsSimple\":[],\"usedVersions\":{\"12.0.5\":[\"repo-a\"]},\"usedByRepos\":[\"repo-a\"],\"versions\":[ {\"version\":\"12.0.5\",\"inUse\":true,\"note\":\"stub\"} ]}");
            // probing a package the folder does not carry is a typed refusal — and the stub survives untouched
            if (CompatCache.ProbeFolder(feedDir, probeCacheDir, "Contoso.InUse") == 0) throw new Exception("a probe with no matching nupkgs must refuse");
            var inuseCache = CompatCache.Load(probeCacheDir, "Contoso.InUse") ?? throw new Exception("in-use cache missing");
            // the folder has no Contoso.InUse nupkg — the stub record must survive untouched
            var inuseStub = inuseCache.Versions.FirstOrDefault(v => v.Version == "12.0.5") ?? throw new Exception("the unprobed in-use stub must survive");
            if (!inuseStub.InUse || inuseStub.TargetFrameworks.Count != 0) throw new Exception("the stub must keep InUse and stay undetermined");
            // and when the folder DOES carry the pinned version, it gets probed despite not being latest-of-major
            var inusePath = Path.Combine(feedDir, "contoso.inuse.12.0.5.nupkg");
            using (var zip2 = System.IO.Compression.ZipFile.Open(inusePath, System.IO.Compression.ZipArchiveMode.Create))
                zip2.CreateEntry("lib/netstandard2.0/lib.dll");
            if (CompatCache.ProbeFolder(feedDir, probeCacheDir, "Contoso.InUse") != 0) throw new Exception("second in-use probe exited non-zero");
            var inuseProbed = CompatCache.Load(probeCacheDir, "Contoso.InUse")!.Versions.FirstOrDefault(v => v.Version == "12.0.5")!;
            if (inuseProbed.TargetFrameworks.Count != 1 || !inuseProbed.InUse)
                throw new Exception("the pinned version must gain TFM records and KEEP its InUse flag through the probe");

            Console.WriteLine("ok   upgrade-plan-layer (pegs merge tighten/loosen-refuse/forceMax; per-TFM ceiling incl. the silent-TFM-bump defense; peg bounds; discover-max folder probe)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL upgrade-plan-layer: {ex.Message}"); }

        // ---- slice 2: the estate join, the update driver, the estate view ----
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-upgradeplan2-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var cacheDir2 = Path.Combine(root, "cache"); Directory.CreateDirectory(cacheDir2);
            var fixture2 = Path.Combine(root, "fixture"); Directory.CreateDirectory(Path.Combine(fixture2, "input"));
            var reposRoot = Path.Combine(root, "repos"); Directory.CreateDirectory(reposRoot);
            var repoA = Path.Combine(reposRoot, "repo-a"); Directory.CreateDirectory(repoA);
            var repoB = Path.Combine(reposRoot, "repo-b"); Directory.CreateDirectory(repoB);
            // the two checkouts (LF; the csproj pin sits at line 7 per the fact below)
            File.WriteAllText(Path.Combine(repoA, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net8.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageReference Include=\"Contoso.Tracking\" Version=\"4.19.0\" />\n    <PackageReference Include=\"UASamples.Component\" Version=\"13.0.1\" />\n  </ItemGroup>\n</Project>\n");
            File.WriteAllText(Path.Combine(repoB, "Directory.Packages.props"),
                "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"UASamples.Component\" Version=\"15.0.3\" />\n  </ItemGroup>\n</Project>\n");
            // ua update binds a checkout before it derives an edit: repo-a is a git repository at a commit, its
            // origin names it, and its rows state that commit. (repo-b is only ever planned or refused.)
            Push.Git(repoA, "init -q .", out _, out _);
            Push.Git(repoA, "config user.email ua@test", out _, out _);
            Push.Git(repoA, "config user.name ua-selftest", out _, out _);
            Push.Git(repoA, "add -A", out _, out _);
            Push.Git(repoA, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(repoA, $"remote add origin \"{Path.Combine(root, "remotes", "repo-a")}\"", out _, out _);
            Push.Git(repoA, "rev-parse HEAD", out var headA, out _);
            string Ev(string json) => json.Replace("\"commitSha\":\"x\"", $"\"commitSha\":\"{headA.Trim()}\"", StringComparison.Ordinal); // the rows state the commit repo-a is at
            File.WriteAllText(Path.Combine(fixture2, "input", "package-evidence.v0.json"),
                Ev("{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[ {\"repo\":\"repo-a\",\"packageId\":\"Contoso.Tracking\",\"declaredConstraint\":\"4.19.0\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":6,\"path\":\"App.csproj\",\"projects\":[],\"commitSha\":\"x\"}, {\"repo\":\"repo-a\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":7,\"path\":\"App.csproj\",\"projects\":[],\"commitSha\":\"x\"}, {\"repo\":\"repo-a\",\"packageId\":\"Contoso.Json\",\"declaredConstraint\":\"11.0.2\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":8,\"path\":\"App.csproj\",\"projects\":[],\"commitSha\":\"x\"}, {\"repo\":\"repo-b\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"15.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Directory.Packages.props\",\"tfm\":\"net10.0\",\"line\":3,\"path\":\"Directory.Packages.props\",\"projects\":[],\"commitSha\":\"x\"}]}"));
            // the caches: Component (13.0.2 net8-only / 15.0.4 net10-only — the per-TFM split),
            // Tracking (4.19.2 netstandard2.0 probed; feed list carries 4.25.0), none for Contoso.Json
            Program.WriteArtifactFile(CompatCache.CachePath(cacheDir2, "UASamples.Component"), JsonSerializer.Serialize(new CompatCacheFile
            {
                Id = "UASamples.Component", TotalVersionsAvailable = 4,
                AllVersionsSimple = ["13.0.1", "13.0.2", "15.0.3", "15.0.4"],
                Versions =
                [
                    new CompatVersion { Version = "13.0.2", TargetFrameworks = ["net8.0"], IsLatestForMajor = true, License = "MIT" },
                    new CompatVersion { Version = "15.0.4", TargetFrameworks = ["net10.0"], IsLatestForMajor = true, License = "Apache-2.0" },
                ],
            }, new JsonSerializerOptions { WriteIndented = true }));
            Program.WriteArtifactFile(CompatCache.CachePath(cacheDir2, "Contoso.Tracking"), JsonSerializer.Serialize(new CompatCacheFile
            {
                Id = "Contoso.Tracking", TotalVersionsAvailable = 9,
                AllVersionsSimple = ["4.19.0", "4.19.2", "4.20.0", "4.25.0"],
                Versions = [new CompatVersion { Version = "4.19.2", TargetFrameworks = ["netstandard2.0"], IsLatestForMajor = true }],
            }, new JsonSerializerOptions { WriteIndented = true }));
            // the INGEST half of the same law: TargetFrameworkDeclared scan facts (already in
            // every tracemap scan) land in the fixture as the repo-frameworks channel — no
            // lockfiles or indexed build output needed
            var fwScan = Path.Combine(Path.GetTempPath(), "ua-fw-scan-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(fwScan);
            string FwFact(string tfm) => JsonSerializer.Serialize(new
            {
                factId = "fw-" + tfm, scanId = "s", repo = "repo-x", commitSha = "c",
                factType = "TargetFrameworkDeclared", ruleId = "project.file.v1", evidenceTier = "Tier2Structural",
                evidence = new { filePath = "src/App/App.csproj", startLine = 2, endLine = 2, snippetHash = (string?)null, extractorId = "ProjectFileExtractor", extractorVersion = "project-file/0.1.0" },
                properties = new Dictionary<string, object?> { ["targetFramework"] = tfm },
            }, Json);
            File.WriteAllText(Path.Combine(fwScan, "facts.ndjson"), FwFact("net8.0") + "\n" + FwFact("net9.0;net10.0") + "\n");
            var fwOut = Path.Combine(root, "fw-fixture"); Directory.CreateDirectory(fwOut);
            if (Ingest.Run(new[] { fwScan }, fwOut, null, null, null) != 0) throw new Exception("ingest of the framework-fact scan exited non-zero");
            var fwFile = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(fwOut, "input", "repo-frameworks.v0.json")));
            var fwRepo = fwFile.GetProperty("repos").EnumerateArray().Single();
            var fwTfms = fwRepo.GetProperty("tfms").EnumerateArray().Select(x => x.GetString()).ToList();
            if (fwTfms is not [_, _, _] || fwTfms[0] != "net10.0" || fwTfms[1] != "net8.0" || fwTfms[2] != "net9.0")
                throw new Exception($"the channel must split the plural declaration (ordinal order: got {string.Join(",", fwTfms)})");

            // the lockfile channel: repo TFMs are evidenced HERE on real estates (a csproj
            // PackageReference names no framework). repo-c's facts carry NO tfm — its net9.0
            // group comes only from this file.
            File.WriteAllText(Path.Combine(fixture2, "input", "lockfile-rows.v2.json"),
                "{\"schemaVersion\":\"lockfile-rows.v2\",\"repos\":["
                + "{\"repo\":\"repo-a\",\"rows\":[{\"packageId\":\"UASamples.Component\",\"type\":\"direct\",\"version\":\"13.0.1\",\"lockfile\":\"packages.lock.json\",\"tfm\":\"net8.0\"}]},"
                + "{\"repo\":\"repo-b\",\"rows\":[{\"packageId\":\"UASamples.Component\",\"type\":\"direct\",\"version\":\"15.0.3\",\"lockfile\":\"packages.lock.json\",\"tfm\":\"net10.0\"}]},"
                + "{\"repo\":\"repo-c\",\"rows\":[{\"packageId\":\"UASamples.Component\",\"type\":\"direct\",\"version\":\"13.0.1\",\"lockfile\":\"packages.lock.json\",\"tfm\":\"net9.0\"}]}]}");
            var pegsMaster2 = Path.Combine(root, "pegs-master.json");
            File.WriteAllText(pegsMaster2, "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[{\"packageName\":\"Contoso.Tracking\",\"kind\":\"maxExclusive\",\"version\":\"4.20.0\",\"note\":\"no telemetry\"}]}");

            // 1) the estate join fills the back-references and marks InUse (stub for the unprobed pin)
            if (Upgrade.Join(cacheDir2, fixture2) != 0) throw new Exception("join exited non-zero");
            var joined = CompatCache.Load(cacheDir2, "UASamples.Component") ?? throw new Exception("joined cache missing");
            if (joined.UsedByRepos.Count != 2 || !joined.UsedByRepos.Contains("repo-a") || !joined.UsedByRepos.Contains("repo-b"))
                throw new Exception("usedByRepos must carry both consumers");
            if (joined.UsedVersions["13.0.1"].Single() != "repo-a" || joined.UsedVersions["15.0.3"].Single() != "repo-b")
                throw new Exception("usedVersions must map pinned versions to consumers");
            // the prune: a stale pre-scope entry (a package the scoped estate no longer consumes)
            // must leave the cache — it cannot haunt later censuses as an unexplained row
            var stalePath = CompatCache.CachePath(cacheDir2, "Contoso.PreScope");
            Program.WriteArtifactFile(stalePath, "{\"id\":\"Contoso.PreScope\",\"versionsInspected\":0,\"totalVersionsAvailable\":0,\"fetchedUtc\":\"2026-01-01T00:00:00Z\",\"allVersionsSimple\":[],\"usedVersions\":{},\"usedByRepos\":[],\"versions\":[]}");
            if (Upgrade.Join(cacheDir2, fixture2) != 0) throw new Exception("re-join exited non-zero");
            if (File.Exists(stalePath)) throw new Exception("a stale pre-scope cache entry must be pruned by the join");

            var stub = joined.Versions.FirstOrDefault(v => v.Version == "13.0.1") ?? throw new Exception("pinned-but-unprobed version must gain a stub record");
            if (!stub.InUse || stub.TargetFrameworks.Count != 0) throw new Exception("the stub must be InUse with undetermined TFMs");
            if (joined.Versions.First(v => v.Version == "13.0.2").InUse) throw new Exception("13.0.2 is not pinned by anyone — InUse must stay false");

            // 2) update PLAN for repo-a: Component 13.0.1 → 13.0.2 (per-TFM ceiling), Tracking pegged to 4.19.2
            var (rcPlan, planText) = Upgrade.Update(new Upgrade.UpdateOptions(fixture2, "repo-a", reposRoot, cacheDir2, pegsMaster2, null, Apply: false, OutPath: null, UpdateDotNet: false));
            if (rcPlan != 0) throw new Exception("update plan exited non-zero");
            var plan = JsonSerializer.Deserialize<JsonElement>(planText!);
            var pkgs = plan.GetProperty("packages").EnumerateArray().ToDictionary(p2 => p2.GetProperty("packageName").GetString()!, StringComparer.OrdinalIgnoreCase);
            var comp = pkgs["UASamples.Component"];
            if (comp.GetProperty("status").GetString() != "would-update" || comp.GetProperty("allowedMax").GetString() != "13.0.2")
                throw new Exception($"net8 ceiling must be 13.0.2 with would-update (got {comp.GetProperty("allowedMax").GetString()}/{comp.GetProperty("status").GetString()})");
            var compEdit = comp.GetProperty("edits").EnumerateArray().Single();
            if (compEdit.GetProperty("fromVersion").GetString() != "13.0.1" || compEdit.GetProperty("toVersion").GetString() != "13.0.2" || compEdit.GetProperty("line").GetInt32() != 7)
                throw new Exception("the Component edit must cite the evidenced site (line 7, 13.0.1 → 13.0.2)");
            var tracking = pkgs["Contoso.Tracking"];
            if (tracking.GetProperty("potentialMax").GetString() != "4.25.0" || tracking.GetProperty("allowedMax").GetString() != "4.19.2" || !tracking.GetProperty("pegged").GetBoolean())
                throw new Exception($"the peg must cap Tracking below the feed (got {tracking.GetProperty("allowedMax").GetString()}, potential {tracking.GetProperty("potentialMax").GetString()})");
            var unknown = pkgs["Contoso.Json"];
            // the join already created this package's cache entry (it is CONSUMED — the join records
            // estate knowledge for every consumed package), so pre-probe it reads compat-blocked,
            // never unknown-package (that status exists only before the join)
            if (unknown.GetProperty("status").GetString() != "compat-blocked" || unknown.GetProperty("allowedMax").ValueKind != JsonValueKind.Null)
                throw new Exception($"a consumed-but-unprobed package must read compat-blocked (got {unknown.GetProperty("status").GetString()})");
            var (rcDotNet, _) = Upgrade.Update(new Upgrade.UpdateOptions(fixture2, "repo-a", reposRoot, cacheDir2, pegsMaster2, null, Apply: false, OutPath: null, UpdateDotNet: true));
            if (rcDotNet == 0) throw new Exception("--update-dot-net must be a reserved refusal in V0");

            // 3) APPLY: the csproj bytes change on exactly the two pinned attributes
            var before = File.ReadAllText(Path.Combine(repoA, "App.csproj"));
            var (rcApply, _) = Upgrade.Update(new Upgrade.UpdateOptions(fixture2, "repo-a", reposRoot, cacheDir2, pegsMaster2, null, Apply: true, OutPath: null, UpdateDotNet: false));
            if (rcApply != 0) throw new Exception("update --apply exited non-zero");
            var after = File.ReadAllText(Path.Combine(repoA, "App.csproj"));
            if (!after.Contains("Include=\"UASamples.Component\" Version=\"13.0.2\"") || after.Contains("Version=\"13.0.1\""))
                throw new Exception("the Component pin must now read 13.0.2");
            if (!after.Contains("Include=\"Contoso.Tracking\" Version=\"4.19.2\""))
                throw new Exception("the Tracking pin must be pegged-capped at 4.19.2 (never at the feed's 4.25.0)");
            if (before.Length != after.Length) throw new Exception("same-length replacements must keep the file length stable");

            // 4a) PIN-ABOVE-CEILING: the EVIDENCE carries a pin above the probed ceiling (someone
            // installed 15.0.9 after the last cache refresh) — visible, never a downgrade, no edits
            var above = Path.Combine(root, "fixture-above"); Directory.CreateDirectory(Path.Combine(above, "input"));
            File.WriteAllText(Path.Combine(above, "input", "package-evidence.v0.json"),
                "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[ {\"repo\":\"repo-b\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"15.0.9\",\"format\":\"packagereference\",\"constraintSource\":\"Directory.Packages.props\",\"tfm\":\"net10.0\",\"line\":3,\"path\":\"Directory.Packages.props\",\"projects\":[],\"commitSha\":\"x\"}]}");
            var (_, planB) = Upgrade.Update(new Upgrade.UpdateOptions(above, "repo-b", reposRoot, cacheDir2, null, null, Apply: false, OutPath: null, UpdateDotNet: false));
            var compB = JsonSerializer.Deserialize<JsonElement>(planB!).GetProperty("packages").EnumerateArray().Single();
            if (compB.GetProperty("status").GetString() != "pin-above-ceiling")
                throw new Exception($"a pin above the computed ceiling must be pin-above-ceiling, never a downgrade (got {compB.GetProperty("status").GetString()})");
            if (compB.GetProperty("edits").EnumerateArray().Any()) throw new Exception("pin-above-ceiling must produce no edits");

            // 4b) STALE: the FILE moved since the scan. A checkout is bound before an edit is derived and
            // bound again before anything is written, so a file that differs from the verified state
            // refuses execution by name — never overwrite (the apply law)
            File.WriteAllText(Path.Combine(repoB, "Directory.Packages.props"),
                "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"UASamples.Component\" Version=\"15.0.9\" />\n  </ItemGroup>\n</Project>\n");
            var movedB = File.ReadAllText(Path.Combine(repoB, "Directory.Packages.props"));
            var (rcStale, planS) = (0, null as string);
            var errStale = StderrOf(() => { (rcStale, planS) = Upgrade.Update(new Upgrade.UpdateOptions(fixture2, "repo-b", reposRoot, cacheDir2, null, null, Apply: true, OutPath: null, UpdateDotNet: false)); });
            if (rcStale != Apply.RefusalExit || planS is not null || !errStale.Contains("checkout not verified", StringComparison.Ordinal))
                throw new Exception($"a checkout whose file moved must refuse execution by name (got {rcStale}: {errStale.Trim()})");
            if (File.ReadAllText(Path.Combine(repoB, "Directory.Packages.props")) != movedB) throw new Exception("a refused execution must never overwrite");

            // 5) CURRENT: bring repo-b's pin to the ceiling — status flips to current, zero edits
            File.WriteAllText(Path.Combine(fixture2, "input", "package-evidence.v0.json"),
                "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[ {\"repo\":\"repo-b\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"15.0.4\",\"format\":\"packagereference\",\"constraintSource\":\"Directory.Packages.props\",\"tfm\":\"net10.0\",\"line\":3,\"path\":\"Directory.Packages.props\",\"projects\":[],\"commitSha\":\"x\"}]}");
            var (_, planC) = Upgrade.Update(new Upgrade.UpdateOptions(fixture2, "repo-b", reposRoot, cacheDir2, null, null, Apply: false, OutPath: null, UpdateDotNet: false));
            var cur = JsonSerializer.Deserialize<JsonElement>(planC!).GetProperty("packages").EnumerateArray().Single();
            if (cur.GetProperty("status").GetString() != "current") throw new Exception("a pin at the ceiling must read current");

            // 6) the estate VIEW: TFM groups, potential vs allowed, license shift flagged
            File.WriteAllText(Path.Combine(fixture2, "input", "package-evidence.v0.json"),
                Ev("{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[ {\"repo\":\"repo-a\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":7,\"path\":\"App.csproj\",\"projects\":[],\"commitSha\":\"x\"}, {\"repo\":\"repo-b\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"15.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Directory.Packages.props\",\"tfm\":\"net10.0\",\"line\":3,\"path\":\"Directory.Packages.props\",\"projects\":[],\"commitSha\":\"x\"}]}"));
            // repo-c: the fact carries NO tfm — its group must come from the lockfile channel
            var factsNow = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(fixture2, "input", "package-evidence.v0.json")));
            var factList = new List<string>();
            foreach (var f2 in factsNow.GetProperty("facts").EnumerateArray())
                factList.Add(JsonSerializer.Serialize(f2));
            factList.Add("{\"repo\":\"repo-c\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"line\":2,\"path\":\"Lib.csproj\",\"projects\":[],\"commitSha\":\"x\"}");
            factList.Add("{\"repo\":\"repo-d\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"line\":2,\"path\":\"New.csproj\",\"projects\":[],\"commitSha\":\"x\"}");
            File.WriteAllText(Path.Combine(fixture2, "input", "package-evidence.v0.json"),
                "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[" + string.Join(",", factList) + "]}");
            // repo-d's framework comes ONLY from the repo-frameworks channel (no lockfile rows)
            File.WriteAllText(Path.Combine(fixture2, "input", "repo-frameworks.v0.json"),
                "{\"schemaVersion\":\"repo-frameworks.v0\",\"repos\":[ {\"repo\":\"repo-d\",\"tfms\":[\"net11.0\"]} ]}");
            var (_, viewText) = Upgrade.View(new Upgrade.ViewOptions(fixture2, cacheDir2, null, null, null));
            var view = JsonSerializer.Deserialize<JsonElement>(viewText!);
            var g8 = view.GetProperty("groups").GetProperty("net8.0").EnumerateArray().Single();
            if (g8.GetProperty("allowedMax").GetString() != "13.0.2" || g8.GetProperty("potentialMax").GetString() != "15.0.4")
                throw new Exception($"the net8 group must show allowed 13.0.2 under potential 15.0.4 (got {g8.GetProperty("allowedMax").GetString()}/{g8.GetProperty("potentialMax").GetString()})");
            if (!g8.GetProperty("licenseShift").GetBoolean()) throw new Exception("MIT → Apache-2.0 across majors must flag licenseShift");
            var g9 = view.GetProperty("groups").GetProperty("net9.0").EnumerateArray().Single();
            if (g9.GetProperty("allowedMax").GetString() != "13.0.2")
                throw new Exception($"net9 sits between the two cache records: net10-only 15.0.4 is invisible to it, so 13.0.2 (got {g9.GetProperty("allowedMax").GetString()})");
            var g11 = view.GetProperty("groups").GetProperty("net11.0").EnumerateArray().Single();
            if (g11.GetProperty("allowedMax").GetString() != "15.0.4")
                throw new Exception($"net11 (a repo-frameworks-only repo) admits both records, so the ceiling is 15.0.4 (got {g11.GetProperty("allowedMax").GetString()})");

            Console.WriteLine("ok   upgrade-plan-layer-2 (estate join; update plan+apply under the apply law; peg cap; stale/pin-above-ceiling/current; per-TFM estate view with license shift)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL upgrade-plan-layer-2: {ex.Message}"); }

        // ---- the feed path: version lists + candidate downloads from a NuGet v3 flat container ----
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-feed-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var cacheDir3 = Path.Combine(root, "cache"); Directory.CreateDirectory(cacheDir3);
            // the fake feed (a hermetic HttpMessageHandler — no network): an index with a newer
            // major, a prerelease (never a candidate), and per-version nupkg zips
            byte[] Nupkg(params string[] tfms)
            {
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                    foreach (var tfm in tfms) zip.CreateEntry($"lib/{tfm}/lib.dll");
                return ms.ToArray();
            }
            byte[] MetaNupkgLongForm()
            {
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    var nuspec = zip.CreateEntry("Contoso.Meta.nuspec");
                    using var w = new StreamWriter(nuspec.Open());
                    w.Write("<package><metadata><id>Contoso.Meta</id><version>8.0.5</version><dependencies><group targetFramework=\".NETFramework4.6.1\" /><group targetFramework=\".NETStandard2.0\" /></dependencies></metadata></package>");
                }
                return ms.ToArray();
            }
            byte[] MetaNupkgAnyGroup()
            {
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    var nuspec = zip.CreateEntry("Contoso.Meta2.nuspec");
                    using var w = new StreamWriter(nuspec.Open());
                    w.Write("<package><metadata><id>Contoso.Meta2</id><version>2.9.3</version><dependencies><group><dependency id=\"Contoso.Core\" version=\"1.0\" /></group></dependencies></metadata></package>");
                }
                return ms.ToArray();
            }
            byte[] AnalyzerOnlyNupkg()
            {
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    zip.CreateEntry("analyzers/dotnet/cs/Contoso.dll");
                    var nuspec = zip.CreateEntry("Contoso.Analyzers.nuspec");
                    using var w = new StreamWriter(nuspec.Open());
                    w.Write("<?xml version=\"1.0\"?><package><metadata><id>Contoso.Analyzers</id><version>1.3.180</version></metadata></package>");
                }
                return ms.ToArray();
            }
            var indexServed = ""; var nupkgUrlsServed = new List<string>();
            var handler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url.EndsWith("/v3/v-nuget/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3-flatcontainer/\",\"@type\":\"PackageBaseAddress/3.0.0\"},{\"@id\":\"https://feed.example/v3-reg/\",\"@type\":\"RegistrationsBaseUrl/3.0.0\"}]}"));
                if (url.EndsWith("/contoso.sample/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"versions\":[\"13.0.2\",\"15.0.4\",\"15.0.7-beta\",\"16.0.0\"]}"));
                    if (url.EndsWith("/contoso.sample/13.0.2/contoso.sample.13.0.2.nupkg")) { nupkgUrlsServed.Add(url); return (200, Nupkg("net8.0")); }
                    if (url.EndsWith("/contoso.sample/15.0.4/contoso.sample.15.0.4.nupkg")) { nupkgUrlsServed.Add(url); return (200, Nupkg("net10.0")); }
                    if (url.EndsWith("/contoso.sample/16.0.0/contoso.sample.16.0.0.nupkg")) { nupkgUrlsServed.Add(url); return (200, Nupkg("net11.0")); }
                    return (404, []);
                }
            };
            // the feed path operates on EXISTING cache entries (the join's output) — seed one
            Program.WriteArtifactFile(CompatCache.CachePath(cacheDir3, "Contoso.Sample"),
                JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Sample" }, new JsonSerializerOptions { WriteIndented = true }));
            // the candidate-selection pin (pure): latest per major, in-use added, prerelease never
            var cands = CompatCache.SelectCandidates(new[] { "13.0.2", "15.0.4", "15.0.7-beta", "16.0.0" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "13.0.2" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (string.Join(",", cands) != "13.0.2,15.0.7-beta,16.0.0") throw new Exception($"candidates = latest-per-major INCLUDING prerelease (a record is not a recommendation; major 15's latest is the beta) + in-use (got {string.Join(",", cands)})");

            // the SERVICE INDEX door: paste the NuGet.config URL — the verb resolves
            // PackageBaseAddress itself (a second handler serves the index at that path)
            var indexHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url.EndsWith("/v3/v-nuget/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3-flatcontainer/\",\"@type\":\"PackageBaseAddress/3.0.0\"}]}"));
                    return handler.Responder(url);
                }
            };
            // the OLDER-ARTIFACTORY door: the index advertises NO PackageBaseAddress, and the
            // sibling flat container is verified by a canary on the first cache entry
            var oldIndexHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url.EndsWith("/v3/v-nuget/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/v-nuget/query\",\"@type\":\"SearchQueryService\"}]}"));
                    if (url.Contains("/flatcontainer/contoso.sample/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"versions\":[\"13.0.2\"]}"));
                    if (url.Contains("/flatcontainer/contoso.sample/13.0.2/")) return (200, Nupkg("net8.0"));
                    return (404, []);
                }
            };
            var oldCache = Path.Combine(root, "cache-old"); Directory.CreateDirectory(oldCache);
            Program.WriteArtifactFile(CompatCache.CachePath(oldCache, "Contoso.Sample"),
                JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Sample" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/v-nuget/index.json", oldCache, "Contoso.Sample", null, oldIndexHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the sibling-flat-container canary door must proceed when the canary answers");
            if (CompatCache.Load(oldCache, "Contoso.Sample")!.Versions.Count == 0)
                throw new Exception("the canary door must actually probe through the verified sibling path");
            // and when the sibling does not answer: the typed error lists what the index HAS
            var errOld = new System.IO.StringWriter();
            var savedOld = Console.Error;
            string oldErrText;
            try
            {
                Console.SetError(errOld);
                var deadHandler = new FakeFeedHandler { Responder = url => url.EndsWith("/v3/v-nuget/index.json") ? (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"x\",\"@type\":\"SearchQueryService\"}]}")) : (404, []) };
                _ = CompatCache.ProbeFeed("https://feed.example/v3/v-nuget/index.json", oldCache, "Contoso.Sample", null, deadHandler).GetAwaiter().GetResult();
            }
            finally { Console.SetError(savedOld); }
            oldErrText = errOld.ToString();
            if (!oldErrText.Contains("advertises no PackageBaseAddress") || !oldErrText.Contains("SearchQueryService"))
                throw new Exception($"the dead-sibling error must list the index's actual resources (got: {oldErrText.Split('\n').FirstOrDefault(l => l.Contains("advertised"))?.Trim()})");
            var indexCache = Path.Combine(root, "cache-index"); Directory.CreateDirectory(indexCache);
            Program.WriteArtifactFile(CompatCache.CachePath(indexCache, "Contoso.Sample"),
                JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Sample" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/v-nuget/index.json", indexCache, "Contoso.Sample", null, indexHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("ProbeFeed via the service index exited non-zero");
            if (CompatCache.Load(indexCache, "Contoso.Sample")!.Versions.Count == 0)
                throw new Exception("the service-index door must resolve PackageBaseAddress and probe through it");
            if (CompatCache.ProbeFeed("https://feed.example/v3-flatcontainer/", cacheDir3, "Contoso.Sample", Path.Combine(root, "feed-versions.v1.json"), handler).GetAwaiter().GetResult() != 0)
                throw new Exception("ProbeFeed exited non-zero");
            // URL casing law: lowercase id AND version in both the index and the nupkg URLs
            if (!nupkgUrlsServed.All(u => u.Contains("/contoso.sample/"))) throw new Exception("nupkg URLs must lowercase the id");
            if (nupkgUrlsServed.Any(u => u.Contains("15.0.7-beta"))) throw new Exception("prerelease must never be downloaded");
            var probed3 = CompatCache.Load(cacheDir3, "Contoso.Sample") ?? throw new Exception("feed cache missing");
            if (probed3.TotalVersionsAvailable != 4 || !probed3.AllVersionsSimple.Contains("15.0.7-beta"))
                throw new Exception("allVersionsSimple must be the feed's full list (prerelease listed, never probed)");
            if (CompatCache.Ceiling(probed3, "net8.0", null, null) != "13.0.2" || CompatCache.Ceiling(probed3, "net11.0", null, null) != "16.0.0")
                throw new Exception("the feed probe must extend the per-TFM ceilings (net8=13.0.2, net11=16.0.0)");
            var feedFile = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(root, "feed-versions.v1.json")));
            var fp = feedFile.GetProperty("packages").EnumerateArray().Single();
            var fpId = fp.GetProperty("packageId").GetString();
            var fpVer = fp.GetProperty("version").GetString();
            if (fpId != "Contoso.Sample" || fpVer != "16.0.0")
                throw new Exception($"feed-out must carry the drift contract's latest-stable per package (got {fpId} {fpVer})");
            // the REGISTRATIONS door (JFrog): the index advertises no PackageBaseAddress; versions
            // come from the registration pages and nupkgs download from packageContent
            var regHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url.EndsWith("/v3/af/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"},{\"@id\":\"https://feed.example/v3/af/query\",\"@type\":\"SearchQueryService\"}]}"));
                    if (url.EndsWith("/registration/contoso.jfrog/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.jfrog/page/1.2.0/2.0.0.json\",\"count\":2,\"lower\":\"1.2.0\",\"upper\":\"2.0.0\"}]}"));
                    if (url.EndsWith("/page/1.2.0/2.0.0.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"1.2.0\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.jfrog/1.2.0\"}},{\"catalogEntry\":{\"version\":\"2.0.0\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.jfrog/2.0.0\"}}]}"));
                    if (url.EndsWith("/Download/contoso.jfrog/1.2.0")) return (200, Nupkg("net8.0"));
                    if (url.EndsWith("/Download/contoso.jfrog/2.0.0")) return (200, Nupkg("net10.0"));
                    if (url.EndsWith("/Download/contoso.jfrog/6.0.4")) return (200, BuildOnlyNupkg("netstandard2.0"));
                    if (url.EndsWith("/contoso.collector/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"versions\":[\"6.0.4\"]}"));
                    if (url.EndsWith("/registration/contoso.collector/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.collector/page/6.0.4/6.0.4.json\",\"count\":1,\"lower\":\"6.0.4\",\"upper\":\"6.0.4\"}]}"));
                    if (url.EndsWith("/page/6.0.4/6.0.4.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"6.0.4\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.collector/6.0.4\"}}]}"));
                    return (404, []);
                }
            };
            var regCache = Path.Combine(root, "cache-reg"); Directory.CreateDirectory(regCache);
            Program.WriteArtifactFile(CompatCache.CachePath(regCache, "Contoso.JFrog"),
                JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.JFrog" }, new JsonSerializerOptions { WriteIndented = true }));
            // the collector-class package (build-only assets, no lib — coverlet.collector's shape)
            // must gain its TFM evidence from build/ instead of reading as undetermined
            Program.WriteArtifactFile(CompatCache.CachePath(regCache, "Contoso.Collector"),
                JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Collector" }, new JsonSerializerOptions { WriteIndented = true }));
            byte[] BuildOnlyNupkg(params string[] tfms)
            {
                using var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                    foreach (var tfm in tfms) zip.CreateEntry($"build/{tfm}/pkg.targets");
                return ms.ToArray();
            }
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", regCache, "Contoso.JFrog", null, regHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the registrations door exited non-zero");
            var reg = CompatCache.Load(regCache, "Contoso.JFrog") ?? throw new Exception("registrations cache missing");
            var r12 = reg.Versions.FirstOrDefault(v => v.Version == "1.2.0");
            var r20 = reg.Versions.FirstOrDefault(v => v.Version == "2.0.0");
            if (r12 is null || r12.TargetFrameworks.Single() != "net8.0" || r20 is null || r20.TargetFrameworks.Single() != "net10.0")
                throw new Exception("the registrations door must fetch versions from the pages and nupkgs from packageContent");
            // the build-only probe (the coverlet.collector shape): assets under build/ are evidence
            var ccHandler = new FakeFeedHandler { Responder = url =>
                url == "https://feed.example/v3/af/index.json" ? (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"}]}")) :
                url.EndsWith("/registration/contoso.collector/index.json") ? (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.collector/page/6.0.4/6.0.4.json\",\"count\":1,\"lower\":\"6.0.4\",\"upper\":\"6.0.4\"}]}")) :
                url.EndsWith("/page/6.0.4/6.0.4.json") ? (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"6.0.4\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.collector/6.0.4\"}}]}")) :
                url.Contains("/Download/contoso.collector/6.0.4") ? (200, BuildOnlyNupkg("netstandard2.0")) : (404, []) };
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", regCache, "Contoso.Collector", null, ccHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the collector probe exited non-zero");
            var cc = CompatCache.Load(regCache, "Contoso.Collector")!.Versions.Single();
            if (cc.TargetFrameworks.Single() != "netstandard2.0")
                throw new Exception($"a build-only package must gain its TFMs from build/ (got [{string.Join(",", cc.TargetFrameworks)}])");

            // the ANALYZER shape (StyleCop.Analyzers): only analyzers/ folders, a nuspec with no
            // dependency groups — the evidence of absence of exclusions records "any"
            var anyHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url == "https://feed.example/v3/af/index.json") return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"}]}"));
                    if (url.EndsWith("/registration/contoso.analyzers/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.analyzers/page/1.2.0-beta.556/1.3.180.json\",\"count\":2,\"lower\":\"1.2.0-beta.556\",\"upper\":\"1.3.180\"}]}"));
                    if (url.EndsWith("/page/1.2.0-beta.556/1.3.180.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"1.2.0-beta.556\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.analyzers/1.2.0-beta.556\"}},{\"catalogEntry\":{\"version\":\"1.3.180\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.analyzers/1.3.180\"}}]}"));
                    if (url.EndsWith("/Download/contoso.analyzers/1.2.0-beta.556")) return (200, AnalyzerOnlyNupkg());
                    if (url.EndsWith("/Download/contoso.analyzers/1.3.180")) return (200, AnalyzerOnlyNupkg());
                    return (404, []);
                }
            };
            var anyCache = Path.Combine(root, "cache-any"); Directory.CreateDirectory(anyCache);
            // the estate pins the PRERELEASE (years of beta releases): the join must record the
            // usage evidence instead of dropping it
            Program.WriteArtifactFile(CompatCache.CachePath(anyCache, "Contoso.Analyzers"), JsonSerializer.Serialize(new CompatCacheFile
            {
                Id = "Contoso.Analyzers", UsedVersions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { ["1.2.0-beta.556"] = ["repo-a"] },
                UsedByRepos = ["repo-a"],
                Versions = [new CompatVersion { Version = "1.2.0-beta.556", InUse = true, Note = "prerelease pin" }],
            }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", anyCache, "Contoso.Analyzers", null, anyHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the analyzer probe exited non-zero");
            var anyCacheFile = CompatCache.Load(anyCache, "Contoso.Analyzers") ?? throw new Exception("analyzer cache missing");
            var stable = anyCacheFile.Versions.FirstOrDefault(v => v.Version == "1.3.180") ?? throw new Exception("the stable release must be probed");
            if (stable.TargetFrameworks.Single() != "any") throw new Exception($"an analyzer-only package with no dependency groups must record any (got [{string.Join(",", stable.TargetFrameworks)}])");
            if (CompatCache.SupportsTfm(stable.TargetFrameworks, "net10.0") != true) throw new Exception("any must admit net10.0");
            var beta = anyCacheFile.Versions.First(v => v.Version == "1.2.0-beta.556");
            if (!beta.InUse) throw new Exception("the pinned prerelease keeps InUse through the probe");

            // and the RESOLUTION: prerelease-only pins read prerelease-pin, ceiling shown for reference
            // the EXACT-VERSION law: a specific prerelease pin is semver-comparable — beta→stable
            // is a provable upgrade (verified against VS 2026's NuGet update), not an N3 refusal
            var pp = Upgrade.Resolve(anyCacheFile, ["net10.0"], null, ["1.2.0-beta.556"]);
            if (pp.Status != "would-update" || pp.AllowedMax != "1.3.180")
                throw new Exception($"an exact prerelease pin must resolve to would-update at the stable ceiling (got {pp.Status}/{pp.AllowedMax})");
            // the floating shape stays N3 (its precise scope now)
            var fl = Upgrade.Resolve(anyCacheFile, ["net10.0"], null, ["1.2.0-beta.*"]);
            if (fl.Status != "floating-pin" && fl.Status != "prerelease-pin") throw new Exception($"a floating pin must stay unresolved (got {fl.Status})");

            // ---- the four estate adjudications, pinned: ----
            // (1) the LONG-FORM nuspec (itext7's shape: .NETFramework4.6.1 / .NETStandard2.0 groups,
            //     no lib at all — the meta package): normalized to net461+netstandard2.0, admits net10
            var longHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url == "https://feed.example/v3/af/index.json") return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"}]}"));
                    if (url.EndsWith("/registration/contoso.meta/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.meta/page/8.0.5/9.8.0.json\",\"count\":2,\"lower\":\"8.0.5\",\"upper\":\"9.8.0\"}]}"));
                    if (url.EndsWith("/page/8.0.5/9.8.0.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"8.0.5\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.meta/8.0.5\"}},{\"catalogEntry\":{\"version\":\"9.8.0\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.meta/9.8.0\"}}]}"));
                    if (url.EndsWith("/Download/contoso.meta/8.0.5")) return (200, MetaNupkgLongForm());
                    if (url.EndsWith("/Download/contoso.meta/9.8.0")) return (200, MetaNupkgLongForm());
                    return (404, []);
                }
            };
            var metaCache = Path.Combine(root, "cache-meta"); Directory.CreateDirectory(metaCache);
            Program.WriteArtifactFile(CompatCache.CachePath(metaCache, "Contoso.Meta"), JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Meta" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", metaCache, "Contoso.Meta", null, longHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the long-form meta probe exited non-zero");
            var metaFile = CompatCache.Load(metaCache, "Contoso.Meta") ?? throw new Exception("meta cache missing");
            var meta = metaFile.Versions.First(v => v.Version == "8.0.5");
            if (!meta.TargetFrameworks.Any(t2 => t2.Equals("netstandard2.0", StringComparison.OrdinalIgnoreCase)))
                throw new Exception($"the long-form groups must normalize (got [{string.Join(",", meta.TargetFrameworks)}])");
            if (CompatCache.Ceiling(metaFile, "net10.0", null, null) is null)
                throw new Exception("the itext7 shape must resolve on net10.0 via the normalized netstandard2.0 group");

            // (1b) the SEMVER2 PARTITION door: a package whose plain (semver1) registration 404s
            // (System.CommandLine.Hosting — every version semver2) serves from the /3.6.0 partition
            var partHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url == "https://feed.example/v3/af/index.json") return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"},{\"@id\":\"https://feed.example/v3/af/registration-semver2/\",\"@type\":\"RegistrationsBaseUrl/3.6.0\"}]}"));
                    if (url.EndsWith("/registration/contoso.semver2only/index.json")) return (404, []); // the semver1 partition: BlobNotFound
                    if (url.EndsWith("/registration-semver2/contoso.semver2only/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration-semver2/contoso.semver2only/page/0.3.0-alpha/0.4.0-beta.json\",\"count\":1,\"lower\":\"0.3.0-alpha.19405.1\",\"upper\":\"0.4.0-beta.2\"}]}"));
                    if (url.EndsWith("/page/0.3.0-alpha/0.4.0-beta.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"0.4.0-beta.2\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.semver2only/0.4.0-beta.2\"}}]}"));
                    if (url.Contains("/Download/contoso.semver2only/0.4.0-beta.2")) return (200, Nupkg("net8.0"));
                    return (404, []);
                }
            };
            var partCache = Path.Combine(root, "cache-part"); Directory.CreateDirectory(partCache);
            Program.WriteArtifactFile(CompatCache.CachePath(partCache, "Contoso.Semver2Only"), JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Semver2Only" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", partCache, "Contoso.Semver2Only", null, partHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the semver2-partition fall-through exited non-zero");
            var part = CompatCache.Load(partCache, "Contoso.Semver2Only")!.Versions.Single();
            if (part.Version != "0.4.0-beta.2" || part.TargetFrameworks.Single() != "net8.0")
                throw new Exception("the semver2-only package must serve through the /3.6.0 partition after the plain one 404s");

            // (2) the legacy parse: a net20 asset is .NET FRAMEWORK, not "major 20" — it never admits net5+
            if (CompatCache.SupportsTfm(["net20"], "net10.0") != false) throw new Exception("a net20 (framework 2.0) asset must not admit a modern repo");
            if (CompatCache.SupportsTfm(["net462"], "net10.0") != false) throw new Exception("a net462 asset must not admit a modern repo by parse, not by accident");

            // (3) the xunit meta shape: one dependency group with NO targetFramework -> any
            var anyTfms = CompatCache.SelectCandidates(new[] { "2.9.3" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (anyTfms.Single() != "2.9.3") throw new Exception("candidate selection sanity");
            var metaAnyHandler = new FakeFeedHandler { Responder = url =>
                url == "https://feed.example/v3/af/index.json" ? (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"}]}")) :
                url.EndsWith("/registration/contoso.meta2/index.json") ? (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.meta2/page/2.9.3/2.9.3.json\",\"count\":1,\"lower\":\"2.9.3\",\"upper\":\"2.9.3\"}]}")) :
                url.EndsWith("/page/2.9.3/2.9.3.json") ? (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"2.9.3\",\"packageContent\":\"https://feed.example/v3/af/registration/Download/contoso.meta2/2.9.3\"}}]}")) :
                url.Contains("/Download/contoso.meta2/2.9.3") ? (200, MetaNupkgAnyGroup()) : (404, []) };
            var meta2Cache = Path.Combine(root, "cache-meta2"); Directory.CreateDirectory(meta2Cache);
            Program.WriteArtifactFile(CompatCache.CachePath(meta2Cache, "Contoso.Meta2"), JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Meta2" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", meta2Cache, "Contoso.Meta2", null, metaAnyHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the any-group meta probe exited non-zero");
            var meta2 = CompatCache.Load(meta2Cache, "Contoso.Meta2")!.Versions.Single();
            if (meta2.TargetFrameworks.Single() != "any") throw new Exception($"a group with no targetFramework must record any (got [{string.Join(",", meta2.TargetFrameworks)}])");

            // (3b) THE NET10 GATE: EF Core 11 ships lib/net11.0 only (verified against the real
            // nupkg on nuget.org) — a net10 app must NEVER receive it, whatever the feed top says
            var efCache = new CompatCacheFile
            {
                Id = "Microsoft.EntityFrameworkCore",
                AllVersionsSimple = ["9.0.11", "10.0.2", "11.0.0"],
                Versions =
                [
                    new CompatVersion { Version = "9.0.11", TargetFrameworks = ["net8.0"] },
                    new CompatVersion { Version = "10.0.2", TargetFrameworks = ["net10.0"] },
                    new CompatVersion { Version = "11.0.0", TargetFrameworks = ["net11.0"] },
                ],
            };
            var efGate = Upgrade.Resolve(efCache, ["net10.0"], null, ["10.0.2"]);
            if (efGate.Status != "current" || efGate.AllowedMax != "10.0.2")
                throw new Exception($"the net10 gate must cap EF Core at 10.0.2 (pin at ceiling = current) — 11.0.0 is net11-only (got {efGate.Status}/{efGate.AllowedMax})");
            var efGate11 = Upgrade.Resolve(efCache, ["net11.0"], null, ["10.0.2"]);
            if (efGate11.AllowedMax != "11.0.0") throw new Exception($"a net11 repo takes EF 11 (got {efGate11.AllowedMax})");
            if (Apply.CompareSemver("11.0.0", "10.0.2") <= 0) throw new Exception("sanity: 11 outranks 10");

            // (4) the prerelease-only note: a feed carrying only prerelease versions names it
            var preOnly = new CompatCacheFile
            {
                Id = "Contoso.PreOnly",
                AllVersionsSimple = ["0.4.0-beta.1", "0.4.0-beta.2"],
                Versions = [new CompatVersion { Version = "0.4.0-beta.1", TargetFrameworks = ["net8.0"] }, new CompatVersion { Version = "0.4.0-beta.2", TargetFrameworks = ["net8.0"] }],
            };
            var pre = Upgrade.Resolve(preOnly, ["net8.0"], null, []);
            if (pre.Status != "compat-blocked" || pre.Note is null || !pre.Note.Contains("every published version", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"a prerelease-only package must say so in the note (got {pre.Note})");

            // (5) allowPrerelease: semver rank rules first
            if (Apply.CompareSemver("1.2.0-beta.9", "1.2.0-beta.556") >= 0) throw new Exception("beta.9 must rank BELOW beta.556 (numeric identifiers)");
            if (Apply.CompareSemver("1.2.0", "1.2.0-beta.1") <= 0) throw new Exception("stable must outrank a prerelease of the same core");
            if (Apply.CompareSemver("2.0.0-beta.1", "1.9.3") <= 0) throw new Exception("a higher core outranks any lower stable, prerelease or not");
            // the merge: the estate's flag promotes even without a master flag (OR-merged, noted)
            var apDir = Path.Combine(root, "pegs-ap"); Directory.CreateDirectory(apDir);
            File.WriteAllText(Path.Combine(apDir, "master.json"), "{}");
            File.WriteAllText(Path.Combine(apDir, "estate.json"), "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[ {\"packageName\":\"Contoso.PreOnly\",\"allowPrerelease\":true} ]}");
            var apMerge = Pegs.Merge(Pegs.Load(Path.Combine(apDir, "master.json")), Pegs.Load(Path.Combine(apDir, "estate.json")));
            if (!apMerge.ByPackage["Contoso.PreOnly"].AllowPrerelease) throw new Exception("the estate's allowPrerelease must promote");
            // the resolution flips: prerelease-only + the flag = would-update with the beta ceiling
            var apPeg = apMerge.ByPackage["Contoso.PreOnly"];
            var preAllowed = Upgrade.Resolve(preOnly, ["net8.0"], apPeg, []);
            if (preAllowed.Status != "would-update" || preAllowed.AllowedMax != "0.4.0-beta.2")
                throw new Exception($"allowPrerelease must resolve the prerelease-only ceiling (got {preAllowed.Status}/{preAllowed.AllowedMax})");
            // and WITHOUT the flag the same package stays blocked (the conservative default)
            var preBlocked = Upgrade.Resolve(preOnly, ["net8.0"], null, []);
            if (preBlocked.Status != "compat-blocked") throw new Exception("without the flag the prerelease-only package stays blocked");

            // the METADATA-FIRST probe (Joe's API way): dependencyGroups in the registration pages
            // answer compatibility WITHOUT downloading — the download counter must stay at zero
            // for a metadata-resolved package
            var dlCount = 0;
            var metaHandler = new FakeFeedHandler
            {
                Responder = url =>
                {
                    if (url == "https://feed.example/v3/af/index.json") return (200, System.Text.Encoding.UTF8.GetBytes("{\"resources\":[{\"@id\":\"https://feed.example/v3/af/registration/\",\"@type\":\"RegistrationsBaseUrl\"}]}"));
                    if (url.EndsWith("/registration/contoso.meta3/index.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"@id\":\"https://feed.example/v3/af/registration/contoso.meta3/page/1.1.0/1.2.0.json\",\"count\":2,\"lower\":\"1.1.0\",\"upper\":\"1.2.0\"}]}"));
                    if (url.EndsWith("/page/1.1.0/1.2.0.json")) return (200, System.Text.Encoding.UTF8.GetBytes("{\"items\":[{\"catalogEntry\":{\"version\":\"1.1.0\",\"dependencyGroups\":[{\"targetFramework\":\"net8.0\"}]}},{\"catalogEntry\":{\"version\":\"1.2.0\",\"dependencyGroups\":[{\"targetFramework\":\"net10.0\"}]}}]}"));
                    if (url.Contains("/Download/contoso.meta3/")) { dlCount++; return (200, Nupkg("net8.0")); }
                    return (404, []);
                }
            };
            var meta3Cache = Path.Combine(root, "cache-meta3"); Directory.CreateDirectory(meta3Cache);
            Program.WriteArtifactFile(CompatCache.CachePath(meta3Cache, "Contoso.Meta3"), JsonSerializer.Serialize(new CompatCacheFile { Id = "Contoso.Meta3" }, new JsonSerializerOptions { WriteIndented = true }));
            if (CompatCache.ProbeFeed("https://feed.example/v3/af/index.json", meta3Cache, "Contoso.Meta3", null, metaHandler).GetAwaiter().GetResult() != 0)
                throw new Exception("the metadata-first probe exited non-zero");
            if (dlCount != 0) throw new Exception($"metadata-resolved versions must not download (got {dlCount} download(s))");
            var metaRec = CompatCache.Load(meta3Cache, "Contoso.Meta3")!.Versions.FirstOrDefault(v => v.Version == "1.2.0");
            if (metaRec is null || !metaRec.TargetFrameworks.Contains("net10.0") || metaRec.Note is null || !metaRec.Note.Contains("registration metadata"))
                throw new Exception($"the metadata evidence must land in the record (got {metaRec?.Version}: [{string.Join(",", metaRec?.TargetFrameworks ?? [])}] {metaRec?.Note})");

            // the ceiling cap: a probed record above the feed's list is not a recommendation
            probed3.Versions.Add(new CompatVersion { Version = "99.0.0", TargetFrameworks = ["net8.0"] });
            if (CompatCache.Ceiling(probed3, "net8.0", null, null, maxVersion: "16.0.0") != "13.0.2")
                throw new Exception("the feed cap must exclude probed versions above the feed's list");
            // systemic failure readability: a 401 feed names the credential fix on every line
            var errCap = new System.IO.StringWriter();
            var savedErr = Console.Error;
            string warnLine;
            try
            {
                Console.SetError(errCap);
                var authHandler = new FakeFeedHandler { Responder = _ => (401, []) };
                _ = CompatCache.ProbeFeed("https://feed.example/v3-flatcontainer/", cacheDir3, "Contoso.Sample", null, authHandler).GetAwaiter().GetResult(); // the discarded-task trap: parallel work escaped the stderr capture
            }
            finally { Console.SetError(savedErr); }
            warnLine = errCap.ToString().Split('\n').FirstOrDefault(l => l.Contains("not fetchable")) ?? "";
            if (!warnLine.Contains("401") || !warnLine.Contains("NUGET_FEED_USER")) throw new Exception($"a 401 feed must name the credential fix (got: {warnLine.Trim()})");

            // ---- the all-max batch driver on a synthetic 3-repo estate (api -> consumers) ----
            // PER LAYER, PR MERGE, NEW VERSION: the feed is the barrier — a consumer moves only to
            // what is PUBLISHED; the operator drives the cadence between sweeps
            try
            {
            var amFixture = Path.Combine(root, "am-fixture"); Directory.CreateDirectory(Path.Combine(amFixture, "input"));
            var amRepos = Path.Combine(root, "am-repos"); Directory.CreateDirectory(amRepos);
            foreach (var (leaf, pins) in new[] {
                ("am-api", new[] { ("UASamples.Component", "15.0.3") }),
                ("am-consumer1", new[] { ("UASamples.Component", "13.0.2"), ("Contoso.Json", "11.0.2") }),
                ("am-consumer2", new[] { ("UASamples.Component", "13.0.1") }),
            })
            {
                var dir = Path.Combine(amRepos, leaf); Directory.CreateDirectory(dir);
                var lines = new List<string> { "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>" };
                foreach (var (pkg, ver) in pins) lines.Add($"    <PackageReference Include=\"{pkg}\" Version=\"{ver}\" />");
                lines.Add("  </ItemGroup>"); lines.Add("</Project>"); lines.Add("");
                File.WriteAllText(Path.Combine(dir, leaf + ".csproj"), string.Join("\n", lines));
            }
            // each checkout is a git repository at a commit, its origin names it, and its rows state that commit:
            // ua update binds a checkout before it derives an edit, and binds it again before it writes
            var amHead = new Dictionary<string, string>();
            foreach (var (leaf, _) in new[] { ("am-api", Array.Empty<string>()), ("am-consumer1", Array.Empty<string>()), ("am-consumer2", Array.Empty<string>()) })
            {
                var dir = Path.Combine(amRepos, leaf);
                Push.Git(dir, "init -q .", out _, out _);
                Push.Git(dir, "config user.email ua@test", out _, out _);
                Push.Git(dir, "config user.name ua-selftest", out _, out _);
                Push.Git(dir, "add -A", out _, out _);
                Push.Git(dir, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
                Push.Git(dir, $"remote add origin \"{Path.Combine(root, "am-remotes", leaf)}\"", out _, out _);
                Push.Git(dir, "rev-parse HEAD", out var amSha, out _);
                amHead[leaf] = amSha.Trim();
            }
            // each row names the line its element stands on (the references sit from line 3): a site is an edit only
            // where the evidence puts it
            var amFacts = new List<string>
            {
                "{\"repo\":\"am-api\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"15.0.3\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net11.0\",\"line\":3,\"path\":\"am-api.csproj\",\"projects\":[],\"commitSha\":\"x\"}",
                "{\"repo\":\"am-consumer1\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.2\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"path\":\"am-consumer1.csproj\",\"projects\":[],\"commitSha\":\"x\"}",
                "{\"repo\":\"am-consumer1\",\"packageId\":\"Contoso.Json\",\"declaredConstraint\":\"11.0.2\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":4,\"path\":\"am-consumer1.csproj\",\"projects\":[],\"commitSha\":\"x\"}",
                "{\"repo\":\"am-consumer2\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"path\":\"am-consumer2.csproj\",\"projects\":[],\"commitSha\":\"x\"}",
            };
            for (var i = 0; i < amFacts.Count; i++) // each repository's rows state the commit its checkout is at
                foreach (var (leaf, sha) in amHead)
                    if (amFacts[i].Contains($"\"repo\":\"{leaf}\",", StringComparison.Ordinal)) amFacts[i] = amFacts[i].Replace("\"commitSha\":\"x\"", $"\"commitSha\":\"{sha}\"", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(amFixture, "input", "package-evidence.v0.json"),
                "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[" + string.Join(",", amFacts) + "]}");
            File.WriteAllText(Path.Combine(amFixture, "input", "repo-frameworks.v0.json"),
                "{\"schemaVersion\":\"repo-frameworks.v0\",\"repos\":[ {\"repo\":\"am-api\",\"tfms\":[\"net11.0\"]},{\"repo\":\"am-consumer1\",\"tfms\":[\"net8.0\"]},{\"repo\":\"am-consumer2\",\"tfms\":[\"net8.0\"]} ]}");
            var amCache = Path.Combine(root, "am-cache"); Directory.CreateDirectory(amCache);
            Program.WriteArtifactFile(CompatCache.CachePath(amCache, "UASamples.Component"), JsonSerializer.Serialize(new CompatCacheFile
            {
                Id = "UASamples.Component", AllVersionsSimple = ["13.0.2", "15.0.4"],
                Versions = [new CompatVersion { Version = "15.0.4", TargetFrameworks = ["net11.0"] }, new CompatVersion { Version = "13.0.2", TargetFrameworks = ["net8.0"] }],
            }, new JsonSerializerOptions { WriteIndented = true }));
            var amOut = Path.Combine(root, "am-out"); Directory.CreateDirectory(amOut);
            // PLAN mode: 3 per-repo plans; the api (net11) caps at 15.0.4, the consumers (net8) at 13.0.2 — THE LAYER BARRIER
            var (rcAm, planned, applied, skipped) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(amFixture, amRepos, amCache, null, null, Apply: false, amOut));
            if (rcAm != 0 || planned != 3 || applied != 0 || skipped.Count != 0) throw new Exception($"the all-max plan must cover 3 repos (got {planned}/{applied}/{skipped.Count})");
            var apiPlan = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(amOut, "am-api.update-plan.json")));
            var apiRow = apiPlan.GetProperty("packages").EnumerateArray().Single();
            if (apiRow.GetProperty("allowedMax").GetString() != "15.0.4") throw new Exception($"the net11 api takes 15.0.4 (got {apiRow.GetProperty("allowedMax").GetString()})");
            var c2Plan = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(amOut, "am-consumer2.update-plan.json")));
            var c2Row = c2Plan.GetProperty("packages").EnumerateArray().Single();
            if (c2Row.GetProperty("allowedMax").GetString() != "13.0.2")
                throw new Exception($"the net8 consumer's ceiling must stay at 13.0.2 — 15.0.4 is net11-only: THE LAYER BARRIER (got {c2Row.GetProperty("allowedMax").GetString()})");
            if (c2Row.GetProperty("status").GetString() != "would-update")
                throw new Exception($"...but 13.0.1 -> 13.0.2 is a legitimate within-net8 move (got {c2Row.GetProperty("status").GetString()})");
            // APPLY mode: the api's pin moves in the real checkout; the consumers stay (current)
            var (rcAmApply, _, appliedAm, _) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(amFixture, amRepos, amCache, null, null, Apply: true, amOut));
            if (rcAmApply != 0 || appliedAm != 3) throw new Exception($"the all-max apply must cover 3 repos (got {appliedAm})");
            if (!File.ReadAllText(Path.Combine(amRepos, "am-api", "am-api.csproj")).Contains("Version=\"15.0.4\""))
                throw new Exception("the api's pin must now read 15.0.4");
            if (!File.ReadAllText(Path.Combine(amRepos, "am-consumer2", "am-consumer2.csproj")).Contains("Version=\"13.0.2\""))
                throw new Exception("the net8 consumer must move to 13.0.2 — within its layer, never past the barrier");
            // the skip receipt: a repo with no checkout
            File.WriteAllText(Path.Combine(amFixture, "input", "package-evidence.v0.json"),
                "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[ {\"repo\":\"am-ghost\",\"packageId\":\"UASamples.Component\",\"declaredConstraint\":\"13.0.1\",\"format\":\"packagereference\",\"constraintSource\":\"Project\",\"tfm\":\"net8.0\",\"line\":3,\"path\":\"g.csproj\",\"projects\":[],\"commitSha\":\"x\"} ]}");
            var (rcGhost, plannedGhost, _, skippedGhost) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(amFixture, amRepos, amCache, null, null, Apply: true, amOut));
            if (rcGhost != 0 || plannedGhost != 0 || skippedGhost.Count != 1 || !skippedGhost[0].Contains("no checkout"))
                throw new Exception($"a repo without a checkout must carry a skip receipt (got {plannedGhost}/{skippedGhost.Count})");

            Console.WriteLine("ok   all-max-driver (per-repo plans; the layer barrier via feed truth; per-repo apply; the skip receipt)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL all-max-driver: {ex.Message}"); }

        Console.WriteLine("ok   feed-path (URL casing; index parse; prerelease never a candidate; per-major download; feed-out drift contract; ceiling cap)"); pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL feed-path: {ex.Message}"); }

        // ---- legacy consumer TFMs: .NET FRAMEWORK consumers against modern-only assets ----
        // THE CONSUMER RULE (docs/UPGRADE-PLAN-DESIGN.md): a consumer TFM is CLASSIFIED before
        // any package asset is compared with it. net472 is .NET Framework 4.7.2 — not "major
        // 472" — so a net8.0-only asset admits nothing for it. Where support cannot be
        // established the outcome is an explicit compat-blocked (unsupported, or unknown) with
        // no actionable edit: never a guessed ceiling.
        try
        {
            var bad = new List<string>();
            void Table(string consumer, bool? want, params string[] assets)
            {
                var got = CompatCache.SupportsTfm(assets, consumer);
                if (got != want) bad.Add($"[{string.Join(",", assets)}] x {consumer} = {(got is null ? "unknown" : got.Value ? "admitted" : "not admitted")} (want {(want is null ? "unknown" : want.Value ? "admitted" : "not admitted")})");
            }
            // a .NET Framework consumer: a modern-only asset admits NOTHING
            Table("net472", false, "net8.0");
            Table("net472", false, "net10.0");
            Table("net48", false, "net8.0", "net10.0");
            Table("net481", false, "net10.0");
            // ...a framework asset admits at or below the consumer (NuGet's nearest-below selection)
            Table("net48", true, "net8.0", "net9.0", "net472");      // a multi-target package: its framework asset decides
            Table("net48", true, "net472");
            Table("net472", false, "net48");                         // a NEWER framework asset
            Table("net48", false, "net481");
            Table("net40", true, "net20", "net40");
            Table("net40", false, "net45");
            Table("net35", false, "net40");
            // the netstandard shortcut, read per consumer kind
            Table("net472", true, "netstandard2.0");
            Table("net461", true, "netstandard2.0");                 // .NET Framework 4.6.1 is where netstandard2.0 starts
            Table("net46", false, "netstandard2.0");
            Table("net45", false, "netstandard2.0");
            Table("net48", false, "netstandard2.1");                 // netstandard2.1 never ran on .NET Framework
            Table("net481", false, "netstandard2.1");
            Table("net48", true, "netstandard2.0", "netstandard2.1"); // an asset SET is admitted when any one asset admits
            Table("net48", false, "netstandard1.6");                 // not established by this table: never guessed
            Table("net472", true, "any");                            // the evidence-of-absence case holds for every consumer
            Table("net472", false, "net8.0", "");                     // an unreadable asset string admits nothing
            Table("net472", true, "net8.0", "net472", "");            // ...and never hides a readable one
            // the long nuspec spellings of an ASSET
            Table("net472", true, ".NETFramework4.5");
            Table("net48", true, ".NETFramework,Version=v4.5");
            Table("net462", true, ".NETStandard,Version=v2.0");
            Table("net48", false, ".NETCoreApp,Version=v8.0");
            // the long NuGet spellings of a CONSUMER (the lockfile / deps.json channel)
            Table(".NETFramework,Version=v4.8", true, "net48");
            Table(".NETFramework,Version=v4.8", true, "net472");
            Table(".NETFramework,Version=v4.7.2", false, "net48");
            Table(".NETFramework4.8", true, "net472");
            Table(".NETFramework4.8", false, "net8.0");
            Table(".NETCoreApp,Version=v8.0", true, "net8.0");
            Table(".NETCoreApp,Version=v8.0", false, "net10.0");
            Table(".NETCoreApp,Version=v10.0", true, "net8.0");
            Table(".NETCoreApp,Version=v10.0", true, "netstandard2.0");
            // a consumer this table cannot classify is UNKNOWN — never a guessed admit
            Table("netcoreapp3.1", null, "net8.0");
            Table(".NETCoreApp,Version=v3.1", null, "net8.0");
            Table("netstandard2.0", null, "net8.0");
            Table(".NETStandard,Version=v2.0", null, "netstandard2.0");
            Table("uap10.0", null, "net8.0");
            Table("win8", null, "net8.0");
            Table("net10", null, "net8.0");                          // the versionless modern spelling is ambiguous
            Table("", null, "net8.0");
            // modern consumers: the V1 derivation table, unchanged
            Table("net8.0", true, "net8.0");
            Table("net8.0", false, "net10.0");
            Table("net8.0", true, "netstandard2.0");
            Table("net8.0", true, "netstandard2.1");
            Table("net8.0", false, "netstandard1.6");
            Table("net8.0", false, "net472");
            Table("net10.0", false, "net20");
            Table("net10.0-windows", true, "net8.0");
            Table("net10.0-windows", true, "net10.0");
            Table("net8.0-windows10.0.19041.0", false, "net10.0");
            Table("net9.0", false, ".NETCoreApp,Version=v10.0");        // a runtime never runs a NEWER package framework
            Table("net10.0", true, ".NETCoreApp,Version=v9.0");
            Table("net8.0", true, ".NETStandard,Version=v2.0");
            Table("net11.0", true, "netstandard2.0");
            if (bad.Count > 0) throw new Exception($"{bad.Count} admission(s) wrong: " + string.Join("; ", bad));
            Console.WriteLine("ok   legacy-tfm-table (the consumer TFM is classified before any asset is compared: framework assets at-or-below, netstandard2.0 from 4.6.1, modern assets never; long NuGet spellings on both sides; an unclassifiable consumer is unknown; the modern table unchanged)");
            pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL legacy-tfm-table: {ex.Message}"); }

        // the same rule through the resolution doors (the ceiling, the peg-bound ceiling, the
        // pin math) over the synthetic legacy estate, including two packages probed for real
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-legacytfm-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var estate = BuildLegacyEstate(root);
            CompatCacheFile Load(string id) => CompatCache.Load(estate.Cache, id) ?? throw new Exception($"cache entry {id} missing");
            var modern = Load("Contoso.Modern"); var legacy = Load("Contoso.Legacy"); var cross = Load("Contoso.Cross");
            var newer = Load("Contoso.Newer"); var any = Load("Contoso.Any"); var stub = Load("Contoso.Stub");
            var probed = Load("Contoso.Probed"); var framework = Load("Contoso.Framework"); var mangled = Load("Contoso.Mangled");
            if (probed.Versions.Count != 2 || framework.Versions.Count != 2) throw new Exception($"the real probe must record both packages' versions (got {probed.Versions.Count}/{framework.Versions.Count})");
            var bad = new List<string>();
            void Ceiling(CompatCacheFile cache, string tfm, string? want, string? boundKind = null, string? boundVersion = null)
            {
                var got = CompatCache.Ceiling(cache, tfm, boundKind, boundVersion);
                if (got != want) bad.Add($"ceiling {cache.Id} x {tfm}{(boundKind is null ? "" : $" [{boundKind} {boundVersion}]")} = {got ?? "none"} (want {want ?? "none"})");
            }
            void Resolve(CompatCacheFile cache, string tfms, string pins, string wantStatus, string? wantMax, Pegs.Resolved? peg = null, string? noteContains = null, string? noteLacks = null)
            {
                var r = Upgrade.Resolve(cache, tfms.Length == 0 ? [] : tfms.Split('|'), peg, pins.Split('|'));
                if (r.Status != wantStatus || r.AllowedMax != wantMax || (noteContains is not null && (r.Note is null || !r.Note.Contains(noteContains, StringComparison.OrdinalIgnoreCase)))
                    || (noteLacks is not null && r.Note is not null && r.Note.Contains(noteLacks, StringComparison.OrdinalIgnoreCase)))
                    bad.Add($"resolve {cache.Id} x [{tfms}] pins [{pins}]{(peg is null ? "" : $" peg {peg.BoundKind ?? "forceMax"} {peg.BoundVersion ?? peg.FloorVersion}")} = {r.Status}/{r.AllowedMax ?? "none"} (want {wantStatus}/{wantMax ?? "none"}) — {r.Note}");
            }
            // the ceiling per consumer TFM: a .NET Framework consumer never sees a modern-only package...
            Ceiling(modern, "net472", null);
            Ceiling(modern, "net48", null);
            Ceiling(modern, ".NETFramework,Version=v4.8", null);
            Ceiling(newer, "net472", null);
            Ceiling(newer, "net48", "1.0.0");
            // ...and does see what supports it: legacy-only assets, at or below
            Ceiling(legacy, "net472", "2.0.0");
            Ceiling(legacy, ".NETFramework,Version=v4.8", "2.0.0");
            Ceiling(legacy, "net45", "1.2.0");
            Ceiling(legacy, "net40", "1.2.0");
            Ceiling(legacy, "net35", null);
            Ceiling(cross, "net472", "3.0.0");
            Ceiling(cross, "net461", "3.0.0");                       // at the netstandard2.0 threshold (4.6.1) the netstandard2.0 asset admits it, though its framework asset (net462) sits above
            Ceiling(cross, "net46", null);                           // one step below the threshold: nothing admits
            Ceiling(cross, "net45", null);
            Ceiling(any, "net472", "1.0.0");
            // the two packages probed for real from .nupkg lib/ folders
            Ceiling(probed, "net472", null);
            Ceiling(probed, "net48", null);
            Ceiling(probed, "net8.0", "13.0.2");
            Ceiling(framework, "net472", "2.0.0");
            Ceiling(framework, "net45", "2.0.0");
            Ceiling(framework, "net40", "1.0.0");
            Ceiling(framework, "net35", null);
            Ceiling(framework, "net8.0", null);
            // an asset group named in the comma spelling (a nuspec dependency group) is recorded in a readable short form
            var commaFeed = Path.Combine(root, "comma-feed"); Directory.CreateDirectory(commaFeed);
            using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(commaFeed, "contoso.comma.1.0.0.nupkg"), System.IO.Compression.ZipArchiveMode.Create))
            {
                using var w = new StreamWriter(zip.CreateEntry("Contoso.Comma.nuspec").Open());
                w.Write("<package><metadata><id>Contoso.Comma</id><version>1.0.0</version><dependencies><group targetFramework=\".NETCoreApp,Version=v8.0\" /><group targetFramework=\".NETFramework,Version=v4.7.2\" /></dependencies></metadata></package>");
            }
            var commaCache = Path.Combine(root, "comma-cache"); Directory.CreateDirectory(commaCache);
            if (CompatCache.ProbeFolder(commaFeed, commaCache, null) != 0) throw new Exception("the comma-spelled nuspec package did not probe");
            var comma = CompatCache.Load(commaCache, "Contoso.Comma")!.Versions.Single();
            if (!comma.TargetFrameworks.SequenceEqual(["net472", "net8.0"])) bad.Add($"a comma-spelled asset group must be recorded as short forms (got [{string.Join(",", comma.TargetFrameworks)}])");
            if (comma.SupportsNet8 != true) bad.Add($"a net8 asset spelled .NETCoreApp,Version=v8.0 must read supportsNet8 (got {comma.SupportsNet8})");
            Ceiling(CompatCache.Load(commaCache, "Contoso.Comma")!, "net472", "1.0.0");
            Ceiling(CompatCache.Load(commaCache, "Contoso.Comma")!, "net10.0", "1.0.0");
            // the modern positive controls, and the long NuGet consumer spelling
            Ceiling(modern, "net8.0", "13.0.2");
            Ceiling(modern, ".NETCoreApp,Version=v8.0", "13.0.2");
            Ceiling(modern, "net10.0", "15.0.4");
            Ceiling(modern, ".NETCoreApp,Version=v10.0", "15.0.4");
            // a consumer the table cannot classify stays unknown
            Ceiling(modern, "netcoreapp3.1", null);
            Ceiling(legacy, "netstandard2.0", null);
            // the peg bound on the legacy path binds exactly as it does on the modern one
            Ceiling(legacy, "net472", "1.2.0", Pegs.KindMaxExclusive, "2.0.0");
            Ceiling(legacy, "net472", null, Pegs.KindMaxExclusive, "1.2.0");
            Ceiling(legacy, "net472", "2.0.0", Pegs.KindExact, "2.0.0");
            // the resolution: unsupported is explicit, and carries no ceiling
            Resolve(modern, "net472", "13.0.1", "compat-blocked", null, noteContains: "unsupported on net472");
            Resolve(modern, "net48", "13.0.1", "compat-blocked", null, noteContains: "unsupported");
            Resolve(modern, ".NETFramework,Version=v4.8", "13.0.1", "compat-blocked", null, noteContains: "unsupported");
            Resolve(modern, "net472|net8.0", "13.0.1", "compat-blocked", null);                                    // multi-target: one blocked TFM blocks the package
            Resolve(modern, "net472", "13.0.1", "compat-blocked", null, new Pegs.Resolved("Contoso.Modern", null, null, "15.0.4")); // a forceMax floor never lifts the gate
            Resolve(probed, "net472", "13.0.1", "compat-blocked", null, noteContains: "unsupported");
            Resolve(newer, "net472", "0.9.0", "compat-blocked", null);
            Resolve(legacy, "net35", "1.1.0", "compat-blocked", null, noteContains: "unsupported on net35");
            // ...while what supports the consumer still moves
            Resolve(legacy, "net472", "1.1.0", "would-update", "2.0.0");
            Resolve(legacy, ".NETFramework,Version=v4.8", "1.1.0", "would-update", "2.0.0");
            Resolve(legacy, "net45", "1.1.0", "would-update", "1.2.0");
            Resolve(cross, "net472", "1.0.0", "would-update", "3.0.0");
            Resolve(cross, "net45", "1.0.0", "compat-blocked", null);
            Resolve(newer, "net48", "0.9.0", "would-update", "1.0.0");
            Resolve(any, "net472", "0.9.0", "would-update", "1.0.0");
            // pins and exclusions
            Resolve(legacy, "net472", "1.1.0", "would-update", "1.2.0", new Pegs.Resolved("Contoso.Legacy", Pegs.KindMaxExclusive, "2.0.0", null));   // the exclusion
            Resolve(legacy, "net472", "2.0.0", "pin-above-ceiling", "1.2.0", new Pegs.Resolved("Contoso.Legacy", Pegs.KindMaxExclusive, "2.0.0", null)); // reported, never downgraded
            Resolve(legacy, "net472", "1.1.0", "would-update", "2.0.0", new Pegs.Resolved("Contoso.Legacy", Pegs.KindExact, "2.0.0", null));
            Resolve(legacy, "net472", "2.0.0", "current", "2.0.0", new Pegs.Resolved("Contoso.Legacy", Pegs.KindExact, "2.0.0", null));
            Resolve(legacy, "net472", "2.0.0", "current", "2.0.0");                                               // a pin exactly at its ceiling
            Resolve(legacy, "net45", "1.1.0", "floor-violation", "1.2.0", new Pegs.Resolved("Contoso.Legacy", null, null, "2.0.0")); // the floor, unreachable on net45
            Resolve(legacy, "net48", "1.1.0", "would-update", "2.0.0", new Pegs.Resolved("Contoso.Legacy", null, null, "2.0.0"));
            Resolve(any, "net472", "0.9.0", "would-update", "1.0.0", new Pegs.Resolved("Contoso.Any", Pegs.KindExact, "1.0.0", null));
            Resolve(any, "net472", "1.0.0", "current", "1.0.0", new Pegs.Resolved("Contoso.Any", Pegs.KindExact, "1.0.0", null));
            // unknown is explicit, and is not "unsupported": an unclassifiable consumer, or a package with no probed evidence
            Resolve(modern, "netcoreapp3.1", "13.0.1", "compat-blocked", null, noteContains: "unknown");
            Resolve(stub, "net472", "1.0.0", "compat-blocked", null, noteContains: "onboarding");
            // ...as is a probed record whose asset spelling this build cannot read: never called "unsupported"
            Resolve(mangled, "net10.0", "1.0.0", "compat-blocked", null, noteContains: "cannot read", noteLacks: "unsupported");
            Resolve(mangled, "net472", "1.0.0", "compat-blocked", null, noteContains: "cannot read", noteLacks: "unsupported");
            // the controls
            Resolve(modern, "net8.0", "13.0.1", "would-update", "13.0.2");
            Resolve(modern, ".NETCoreApp,Version=v8.0", "13.0.1", "would-update", "13.0.2");
            Resolve(modern, "net10.0", "15.0.3", "would-update", "15.0.4");
            Resolve(modern, "", "13.0.1", "tfm-unknown", null);
            Resolve(null!, "net472", "13.0.1", "unknown-package", null);
            // the second public door: the forceMax floor is unsatisfiable when no version supports the consumer
            var (legacyMax, legacyFloorBroken, legacyFloor) = CompatCache.AllowedMax(legacy, "net472", new Pegs.Resolved("Contoso.Legacy", null, null, "3.0.0"));
            if (legacyMax != "2.0.0" || !legacyFloorBroken || legacyFloor != "3.0.0") bad.Add($"AllowedMax on net472 = {legacyMax}/{legacyFloorBroken}/{legacyFloor} (want 2.0.0/unsatisfiable/3.0.0)");
            var (modernMax, modernFloorBroken, _) = CompatCache.AllowedMax(modern, "net472", new Pegs.Resolved("Contoso.Modern", null, null, "15.0.4"));
            if (modernMax is not null || !modernFloorBroken) bad.Add($"AllowedMax on a modern-only package for net472 = {modernMax ?? "none"}/{modernFloorBroken} (want none/unsatisfiable)");
            if (bad.Count > 0) throw new Exception($"{bad.Count} resolution(s) wrong: " + string.Join("; ", bad));
            Console.WriteLine("ok   legacy-tfm-resolve (per-consumer ceilings incl. two really-probed packages; unsupported = compat-blocked with no ceiling; the exclusion, the exact peg and the floor bind on the legacy path; unknown is distinct; the modern controls unchanged)");
            pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL legacy-tfm-resolve: {ex.Message}"); }

        // ...and through surface 1 (ua update: the per-repo plan, --apply, and the --all-max
        // batch driver). The files are the proof: a packages.config pin of a modern-only
        // package is left exactly where it is; a supported one moves.
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-legacytfm-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var estate = BuildLegacyEstate(root);
            var bad = new List<string>();
            static JsonElement Row(JsonElement report, string package)
            {
                foreach (var row in report.GetProperty("packages").EnumerateArray())
                    if (row.GetProperty("packageName").GetString() == package) return row;
                throw new Exception($"no row for {package}");
            }
            static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            static int Edits(JsonElement row) => row.GetProperty("edits").GetArrayLength();
            (int Rc, string? Text) Plan(string repo, string? pegs = null) =>
                Upgrade.Update(new Upgrade.UpdateOptions(estate.Fixture, repo, estate.Repos, estate.Cache, pegs, null, Apply: false, OutPath: null, UpdateDotNet: false));
            void Expect(string repo, string package, string status, string? allowedMax, int edits, string? pegs = null)
            {
                var (rc, text) = Plan(repo, pegs);
                if (rc != 0 || text is null) { bad.Add($"{repo}: update exited {rc}"); return; }
                var row = Row(JsonSerializer.Deserialize<JsonElement>(text!), package);
                if (Str(row, "status") != status || Str(row, "allowedMax") != allowedMax || Edits(row) != edits)
                    bad.Add($"{repo} x {package}{(pegs is null ? "" : " (pegs)")} = {Str(row, "status")}/{Str(row, "allowedMax") ?? "none"}/{Edits(row)} edit(s) (want {status}/{allowedMax ?? "none"}/{edits}) — {Str(row, "note")}");
            }
            // legacy472 (net472): the modern-only packages are UNSUPPORTED — no ceiling and no edit, for the csproj pin AND the packages.config pin
            Expect("legacy472", "Contoso.Modern", "compat-blocked", null, 0);
            Expect("legacy472", "Contoso.Probed", "compat-blocked", null, 0);      // probed for real
            Expect("legacy472", "Contoso.Newer", "compat-blocked", null, 0);       // a net48 asset sits above a net472 consumer
            // ...while what does support the consumer still moves
            Expect("legacy472", "Contoso.Legacy", "would-update", "2.0.0", 2);     // csproj + packages.config
            Expect("legacy472", "Contoso.Cross", "would-update", "3.0.0", 1);
            Expect("legacy472", "Contoso.Any", "would-update", "1.0.0", 1);
            // legacy48 (the fact's own tfm) and legacy45 (below the netstandard2.0 threshold)
            Expect("legacy48", "Contoso.Modern", "compat-blocked", null, 0);
            Expect("legacy48", "Contoso.Cross", "would-update", "3.0.0", 1);
            Expect("legacy45", "Contoso.Cross", "compat-blocked", null, 0);
            Expect("legacy45", "Contoso.Legacy", "would-update", "1.2.0", 1);
            // the multi-target repo: one unsupported TFM blocks the package for the whole repo
            Expect("multi", "Contoso.Modern", "compat-blocked", null, 0);
            Expect("multi", "Contoso.Cross", "would-update", "3.0.0", 1);
            // the long NuGet lockfile spelling
            Expect("lockfile48", "Contoso.Modern", "compat-blocked", null, 0);
            Expect("lockfile48", "Contoso.Legacy", "would-update", "2.0.0", 1);
            // pins sitting exactly at their ceiling
            Expect("pins48", "Contoso.Newer", "current", "1.0.0", 0);
            Expect("pins48", "Contoso.Legacy", "current", "2.0.0", 0);
            // the controls
            Expect("modern8", "Contoso.Modern", "would-update", "13.0.2", 1);
            Expect("modern10", "Contoso.Modern", "would-update", "15.0.4", 1);
            Expect("unknown", "Contoso.Modern", "tfm-unknown", null, 0);
            // the row's own detail: the packages.config pin of the supported package carries its own edit; the unsupported row says so
            var plan472 = JsonSerializer.Deserialize<JsonElement>(Plan("legacy472").Text!);
            if (!Row(plan472, "Contoso.Legacy").GetProperty("edits").EnumerateArray().Any(e => Str(e, "attribute") == "version" && Str(e, "constraintSource") == "packages.config" && Str(e, "toVersion") == "2.0.0"))
                bad.Add("the packages.config pin of a supported package must carry its own edit (attribute version)");
            var note472 = Str(Row(plan472, "Contoso.Modern"), "note");
            if (note472 is null || !note472.StartsWith("unsupported on net472", StringComparison.Ordinal))
                bad.Add($"the unsupported row must say so (got: {note472 ?? "no note"})");
            if (plan472.GetProperty("tfms").EnumerateArray().Select(x => x.GetString()).ToList() is not ["net472"])
                bad.Add("the report's tfms must echo the consumer's evidence");
            // the exclusion and the exact peg bind on the legacy path; the gate stands under a peg too
            Expect("legacy472", "Contoso.Legacy", "would-update", "1.2.0", 2, estate.PegsExclusion);
            Expect("legacy45", "Contoso.Legacy", "would-update", "1.2.0", 1, estate.PegsExclusion);
            Expect("legacy472", "Contoso.Any", "would-update", "1.0.0", 1, estate.PegsExclusion);
            Expect("pins48", "Contoso.Legacy", "pin-above-ceiling", "1.2.0", 0, estate.PegsExclusion);
            Expect("legacy472", "Contoso.Modern", "compat-blocked", null, 0, estate.PegsExclusion);
            // ...and so does the floor
            Expect("legacy45", "Contoso.Legacy", "floor-violation", "1.2.0", 0, estate.PegsFloor);
            Expect("legacy472", "Contoso.Legacy", "would-update", "2.0.0", 2, estate.PegsFloor);
            // the batch driver, PLAN mode: one report per repo, none carrying a false positive
            var outDir = Path.Combine(root, "all-max-out");
            var (rcAll, planned, applied, skipped) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(estate.Fixture, estate.Repos, estate.Cache, estate.PegsExclusion, null, Apply: false, outDir));
            if (rcAll != 0 || planned != 9 || applied != 0 || skipped.Count != 0) bad.Add($"the all-max plan must cover the 9 repos (got rc {rcAll}, {planned}/{applied}/{skipped.Count})");
            void ExpectPlan(string leaf, string package, string status, string? allowedMax, int edits)
            {
                var row = Row(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(outDir, leaf + ".update-plan.json"))), package);
                if (Str(row, "status") != status || Str(row, "allowedMax") != allowedMax || Edits(row) != edits)
                    bad.Add($"all-max plan {leaf} x {package} = {Str(row, "status")}/{Str(row, "allowedMax") ?? "none"}/{Edits(row)} edit(s) (want {status}/{allowedMax ?? "none"}/{edits})");
                if (row.GetProperty("edits").EnumerateArray().Any(e => e.TryGetProperty("applied", out _))) bad.Add($"all-max plan {leaf} x {package}: a plan-mode report never carries an applied flag");
            }
            ExpectPlan("legacy472", "Contoso.Modern", "compat-blocked", null, 0);
            ExpectPlan("legacy472", "Contoso.Probed", "compat-blocked", null, 0);
            ExpectPlan("legacy472", "Contoso.Newer", "compat-blocked", null, 0);
            ExpectPlan("legacy472", "Contoso.Legacy", "would-update", "1.2.0", 2);
            ExpectPlan("legacy48", "Contoso.Modern", "compat-blocked", null, 0);
            ExpectPlan("legacy45", "Contoso.Cross", "compat-blocked", null, 0);
            ExpectPlan("multi", "Contoso.Modern", "compat-blocked", null, 0);
            ExpectPlan("lockfile48", "Contoso.Modern", "compat-blocked", null, 0);
            ExpectPlan("pins48", "Contoso.Legacy", "pin-above-ceiling", "1.2.0", 0);
            // the batch driver, APPLY mode: the files are the proof
            var (rcApply, plannedApply, appliedApply, skippedApply) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(estate.Fixture, estate.Repos, estate.Cache, estate.PegsExclusion, null, Apply: true, outDir));
            if (rcApply != 0 || plannedApply != 9 || appliedApply != 9 || skippedApply.Count != 0) bad.Add($"the all-max apply must cover the 9 repos (got rc {rcApply}, {plannedApply}/{appliedApply}/{skippedApply.Count})");
            void FileHas(string leaf, string file, string fragment, bool want = true)
            {
                if (File.ReadAllText(Path.Combine(estate.Repos, leaf, file)).Contains(fragment) != want) bad.Add($"{leaf}/{file} must {(want ? "" : "not ")}contain {fragment}");
            }
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Modern\" Version=\"13.0.1\"");
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Probed\" Version=\"13.0.1\"");
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Newer\" Version=\"0.9.0\"");
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Legacy\" Version=\"1.2.0\"");
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Cross\" Version=\"3.0.0\"");
            FileHas("legacy472", "src/Lib.csproj", "Include=\"Contoso.Any\" Version=\"1.0.0\"");
            FileHas("legacy472", "src/packages.config", "id=\"Contoso.Modern\" version=\"13.0.1\"");     // the unsupported packages.config pin: untouched
            FileHas("legacy472", "src/packages.config", "id=\"Contoso.Legacy\" version=\"1.2.0\"");
            FileHas("legacy472", "src/packages.config", "id=\"Contoso.Legacy\" version=\"1.1.0\"", want: false);
            FileHas("legacy48", "src/packages.config", "id=\"Contoso.Modern\" version=\"13.0.1\"");
            FileHas("legacy48", "src/packages.config", "id=\"Contoso.Cross\" version=\"3.0.0\"");
            FileHas("legacy45", "src/Legacy.csproj", "Include=\"Contoso.Cross\" Version=\"1.0.0\"");
            FileHas("legacy45", "src/Legacy.csproj", "Include=\"Contoso.Legacy\" Version=\"1.2.0\"");
            FileHas("multi", "src/Worker.csproj", "Include=\"Contoso.Modern\" Version=\"13.0.1\"");
            FileHas("multi", "src/Worker.csproj", "Include=\"Contoso.Cross\" Version=\"3.0.0\"");
            FileHas("lockfile48", "src/Api.csproj", "Include=\"Contoso.Modern\" Version=\"13.0.1\"");
            FileHas("lockfile48", "src/Api.csproj", "Include=\"Contoso.Legacy\" Version=\"1.2.0\"");
            FileHas("modern8", "src/App.csproj", "Include=\"Contoso.Modern\" Version=\"13.0.2\"");
            FileHas("modern10", "src/App.csproj", "Include=\"Contoso.Modern\" Version=\"15.0.4\"");
            FileHas("unknown", "src/App.csproj", "Include=\"Contoso.Modern\" Version=\"13.0.1\"");
            FileHas("pins48", "src/Pins.csproj", "Include=\"Contoso.Newer\" Version=\"1.0.0\"");
            FileHas("pins48", "src/Pins.csproj", "Include=\"Contoso.Legacy\" Version=\"2.0.0\"");
            // a SECOND apply writes nothing. A checkout the first sweep wrote into is no longer the verified one
            // — it differs from the commit its evidence names — so the sweep receipts each of the seven and
            // leaves every file as the first sweep wrote it. (Commit, then rescan, before the next sweep.) The two
            // checkouts no edit touched still verify.
            var snapshot = Directory.GetFiles(estate.Repos, "*", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).ToDictionary(f => f, File.ReadAllText);
            var (rcSecond, plannedSecond, appliedSecond, skippedSecond) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(estate.Fixture, estate.Repos, estate.Cache, estate.PegsExclusion, null, Apply: true, outDir));
            foreach (var (file, text) in snapshot)
                if (File.ReadAllText(file) != text) bad.Add($"{Path.GetRelativePath(estate.Repos, file)} moved on a SECOND apply");
            if (rcSecond != 0 || plannedSecond != 2 || skippedSecond.Count != 7 || skippedSecond.Any(s => !s.Contains("checkout not verified — the working tree differs from HEAD where an edit is decided", StringComparison.Ordinal) || !s.EndsWith("; nothing written)", StringComparison.Ordinal)))
                bad.Add($"the second sweep must receipt the 7 checkouts it wrote into and verify the other 2 (got rc {rcSecond}, {plannedSecond} planned, receipts: {string.Join(" | ", skippedSecond)})");
            // the plan of a changed checkout derives no edit — an already-applied one is not made again, and an
            // unsupported package never gains one
            var secondPlan = JsonSerializer.Deserialize<JsonElement>(Plan("legacy472").Text!);
            if (Edits(Row(secondPlan, "Contoso.Legacy")) != 0) bad.Add("a second sweep must derive no edit from a checkout the first sweep wrote into");
            if (Edits(Row(secondPlan, "Contoso.Modern")) != 0 || Edits(Row(secondPlan, "Contoso.Probed")) != 0) bad.Add("an unsupported package must never gain an edit, on any sweep");
            if (bad.Count > 0) throw new Exception($"{bad.Count} update check(s) wrong: " + string.Join("; ", bad));
            Console.WriteLine("ok   legacy-tfm-update (per-repo plan and --all-max carry no false positive for net472/net48/net45 consumers; --apply leaves every unsupported csproj and packages.config pin untouched and still moves what supports the consumer; exclusion, exact peg and floor bind; the modern controls unchanged)");
            pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL legacy-tfm-update: {ex.Message}"); }

        // ...and through surface 2 (ua upgrade-plan: the grouped report), which stays per TFM
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ua-legacytfm-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var estate = BuildLegacyEstate(root);
            var (rcV, textV) = Upgrade.View(new Upgrade.ViewOptions(estate.Fixture, estate.Cache, null, null, null));
            if (rcV != 0 || textV is null) throw new Exception($"upgrade-plan exited {rcV}");
            var groups = JsonSerializer.Deserialize<JsonElement>(textV!).GetProperty("groups");
            var bad = new List<string>();
            void Group(string tfm, string package, string status, string? allowedMax, params string[] repos)
            {
                if (!groups.TryGetProperty(tfm, out var rows)) { bad.Add($"upgrade-plan has no [{tfm}] group"); return; }
                var found = rows.EnumerateArray().Where(r => r.GetProperty("packageName").GetString() == package).ToList();
                if (found.Count != 1) { bad.Add($"upgrade-plan [{tfm}] {package}: {found.Count} row(s) (want 1)"); return; }
                var gotRepos = found[0].GetProperty("repos").EnumerateArray().Select(x => x.GetString()!).Order(StringComparer.Ordinal).ToList();
                var gotStatus = found[0].GetProperty("status").GetString();
                var gotMax = found[0].GetProperty("allowedMax").ValueKind == JsonValueKind.String ? found[0].GetProperty("allowedMax").GetString() : null;
                if (gotStatus != status || gotMax != allowedMax || !gotRepos.SequenceEqual(repos.Order(StringComparer.Ordinal)))
                    bad.Add($"upgrade-plan [{tfm}] {package} = {gotStatus}/{gotMax ?? "none"} [{string.Join(",", gotRepos)}] (want {status}/{allowedMax ?? "none"} [{string.Join(",", repos.Order(StringComparer.Ordinal))}])");
            }
            // the .NET Framework groups carry NO false positive
            Group("net472", "Contoso.Modern", "compat-blocked", null, "legacy472", "multi");
            Group("net472", "Contoso.Probed", "compat-blocked", null, "legacy472");
            Group("net472", "Contoso.Newer", "compat-blocked", null, "legacy472");
            Group("net472", "Contoso.Legacy", "would-update", "2.0.0", "legacy472");
            Group("net472", "Contoso.Cross", "would-update", "3.0.0", "legacy472", "multi");
            Group("net472", "Contoso.Any", "would-update", "1.0.0", "legacy472");
            Group("net48", "Contoso.Modern", "compat-blocked", null, "legacy48");
            Group("net48", "Contoso.Cross", "would-update", "3.0.0", "legacy48");
            Group("net48", "Contoso.Newer", "current", "1.0.0", "pins48");
            Group("net45", "Contoso.Cross", "compat-blocked", null, "legacy45");
            Group("net45", "Contoso.Legacy", "would-update", "1.2.0", "legacy45");
            Group(".netframework,version=v4.8", "Contoso.Modern", "compat-blocked", null, "lockfile48");
            Group(".netframework,version=v4.8", "Contoso.Legacy", "would-update", "2.0.0", "lockfile48");
            // the modern groups are untouched (a multi-target repo appears in each of its TFM groups: this row
            // answers for the net8.0 TARGET only — the repo-level verdict is the per-repo plan, and its
            // net472 row above is the blocked one)
            Group("net8.0", "Contoso.Modern", "would-update", "13.0.2", "modern8", "multi");
            Group("net8.0", "Contoso.Cross", "would-update", "3.0.0", "multi");
            Group("net10.0", "Contoso.Modern", "would-update", "15.0.4", "modern10");
            Group("(tfm-unknown)", "Contoso.Modern", "tfm-unknown", null, "unknown");
            // under the exclusion the legacy rows resolve like the per-repo plans do
            var (rcP, textP) = Upgrade.View(new Upgrade.ViewOptions(estate.Fixture, estate.Cache, estate.PegsExclusion, null, null));
            if (rcP != 0 || textP is null) throw new Exception($"upgrade-plan (pegs) exited {rcP}");
            var pegged472 = JsonSerializer.Deserialize<JsonElement>(textP!).GetProperty("groups").GetProperty("net472");
            var peggedLegacy = pegged472.EnumerateArray().Single(r => r.GetProperty("packageName").GetString() == "Contoso.Legacy");
            if (peggedLegacy.GetProperty("status").GetString() != "would-update" || peggedLegacy.GetProperty("allowedMax").GetString() != "1.2.0")
                bad.Add($"upgrade-plan [net472] Contoso.Legacy under the exclusion = {peggedLegacy.GetProperty("status").GetString()}/{peggedLegacy.GetProperty("allowedMax").GetString()} (want would-update/1.2.0)");
            if (bad.Count > 0) throw new Exception($"{bad.Count} group(s) wrong: " + string.Join("; ", bad));
            Console.WriteLine("ok   legacy-tfm-view (the grouped report carries no false positive for .NET Framework consumers, in every TFM spelling; supported packages still resolve; the modern groups unchanged)");
            pass++;
        }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL legacy-tfm-view: {ex.Message}"); }

        // dependency-graph v0 — its own method so a red-check can point a harness at the graph cases alone
        CoverageScopeSelfTest(fixturesRoot, m => { Console.WriteLine("ok   " + m); pass++; }, m => { fail++; Console.WriteLine("FAIL " + m); });
        GraphSelfTest(fixturesRoot, m => { Console.WriteLine("ok   " + m); pass++; }, m => { fail++; Console.WriteLine("FAIL " + m); });

        Console.WriteLine(fail == 0 ? $"SELFTEST PASS ({pass} cases)" : $"SELFTEST FAIL ({fail} failing)");
        return fail == 0 ? 0 : 1;
    }

    // SPEC-015: the same warning can be corroborated in one scan and opaque in another.
    static void CoverageScopeSelfTest(string fixturesRoot, Action<string> ok, Action<string> fail)
    {
        const string echo = "Direct property-mapping coverage reduced: PropertyMappingTruncated.";
        const string signal = "Sample signal";
        const string manifest = "repo.manifest.v1";
        var kind = new { gapKind = "PropertyMappingTruncated" };
        var source = ("csharp.semantic.propertymapping-gap.v1", (object)kind);
        var summary = (manifest, (object)new { message = echo });
        var profile = (manifest, (object)new { gapKind = "scan-profile-reduced-coverage", scanProfile = "package-evidence", message = signal });
        var sidecars = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "testdata-ingest", "tracemap-rich", "sidecars-estate2"));

        const string generic = "Roslyn semantic analysis reported a gap.";
        var linq = ("dotnet.semantic.linq-pipeline.v1", (object)new { gapKind = "linq-pipeline-asenumerable-source-required" });
        Check("linq", [[linq]], "linq-pipeline-asenumerable-source-required", false);
        Check("generic", [[linq, (manifest, new { message = generic })]], generic, true, knownIn: 0);
        Check("generic-alone", [[linq]], generic, true, knownIn: 0);
        Check("source-message", [[(source.Item1, new { gapKind = kind.gapKind, message = signal }), summary]], echo, false);
        Check("source", [[source, summary]], echo, false);
        Check("reversed", [[summary, source]], echo, false);
        Check("alone", [[summary]], echo, true);
        Check("other-dir", [[source], [summary]], echo, true);
        Check("other-summary", [[source, summary], [summary]], echo, true);
        Check("other-summary-first", [[summary], [source, summary]], echo, true);
        Check("wrong-rule", [[("sample.rule.v1", kind), summary]], echo, true);
        Check("ci", [[("sample.ci.v1", new { gapKind = "ci-workflow-unreadable", diagnosticKind = "workspace", message = signal })]], signal, true);
        Check("lock", [[("sample.lock.v1", new { gapKind = "packages-lock-missing", diagnosticKind = "workspace", message = signal })]], signal, true);
        Check("profile", [[profile]], signal, false);
        Check("profile-mismatch", [[profile]], signal, true, scanProfile: "other");
        Check("profile-workspace", [[(manifest, new { gapKind = "scan-profile-reduced-coverage",
            scanProfile = "package-evidence", diagnosticKind = "workspace", message = signal })]], signal, true, scanProfile: "other");
        Check("manifest-same", [[source, summary], []], echo, false, knownIn: 0);
        Check("manifest-other", [[source, summary], []], echo, true, knownIn: 1);
        Check("manifest-other-first", [[], [source, summary]], echo, true, knownIn: 0);
        Check("conflict", [[source, summary, ("sample.rule.v1", new { message = echo })]], echo, true, knownIn: 0);

        void Check(string name, (string Rule, object Properties)[][] groups, string target, bool gap,
            int knownIn = -1, string scanProfile = "package-evidence")
        {
            var root = Directory.CreateTempSubdirectory("ua-coverage-").FullName;
            try
            {
                var dirs = new List<string>();
                for (int i = 0; i < groups.Length; i++)
                {
                    var dir = Directory.CreateDirectory(Path.Combine(root, $"scan{i}")).FullName;
                    dirs.Add(dir);
                    string Fact(string id, string factType, string ruleId, object properties) => JsonSerializer.Serialize(new
                    {
                        factId = id, scanId = $"s{i}", repo = "Sample", commitSha = "c", factType, ruleId,
                        projectPath = "Sample.csproj", evidenceTier = factType == "AnalysisGap" ? "Tier4Unknown" : "Tier2Structural",
                        evidence = new { filePath = "Sample.csproj", startLine = 1, endLine = 1 }, properties
                    });
                    // A producer in each scan keeps the unrelated no-facts gap from masking bad status.
                    var producer = Fact($"p{i}", "PackageProduced", "project.file.v1",
                        new { ecosystem = "nuget", packageName = "Contoso.Sample", manifestKind = "csproj", sourceKind = "build-file" });
                    File.WriteAllLines(Path.Combine(dir, "facts.ndjson"), groups[i].Select((row, j) =>
                        Fact($"f{i}-{j}", "AnalysisGap", row.Rule, row.Properties)).Append(producer));
                    File.WriteAllText(Path.Combine(dir, "scan-manifest.json"), JsonSerializer.Serialize(new
                    {
                        repoName = "Sample", commitSha = "c", analysisLevel = "Level2PackageEvidenceReduced", scanProfile,
                        knownGaps = i == knownIn ? new[] { target } : Array.Empty<string>()
                    }));
                }
                var output = Path.Combine(root, "out");
                if (Ingest.Run(dirs.ToArray(), output, Path.Combine(sidecars, "producer-evidence.v0.json"),
                    Path.Combine(sidecars, "ownership.v0.json"), Path.Combine(sidecars, "delta.json")) != 0)
                    throw new Exception("ingest failed");
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "input", "package-evidence.v0.json")));
                var row = doc.RootElement.GetProperty("scanCoverage").EnumerateArray().Single();
                var status = row.GetProperty("status").GetString();
                if (row.TryGetProperty(gap ? "notes" : "gaps", out var opposite) && opposite.EnumerateArray().Any(x => x.GetString() == target))
                    throw new Exception($"contradictory coverage for {target}");
                if (status != (gap ? "gaps" : "complete") ||
                    !row.GetProperty(gap ? "gaps" : "notes").EnumerateArray().Any(x => x.GetString() == target))
                    throw new Exception($"expected {(gap ? "gap" : "note")} for {target}, got {row.GetRawText()}");
                ok("coverage-" + name);
            }
            catch (Exception ex) { fail($"coverage-{name}: {ex.Message}"); }
            finally { Directory.Delete(root, true); }
        }
    }

// ---- declaration eligibility (TraceMap #1026): PackageReference Include versus Update ----
    // The project-file scanner collapses Include and Update into one row that carries no operation.
    // These cases hand-write rows in exactly the pinned scanner's shape (project-file/0.4.2), run
    // them through the real ingest, the planner, apply and the graph, and assert the consumer rule
    // (Eligibility in Models.cs; docs/schemas/input-schemas.md §3): an unqualified row is edit-site
    // metadata — it never establishes a consumer, activates a pin, adds rule b/d, becomes a declared
    // edge or authorizes an edit. Membership comes from an explicit declaration, or from an
    // independent resolved direct dependency, and from nothing else.
    static void DeclarationEligibilitySelfTest(Action<string> ok, Action<string> fail)
    {
        void Case(string name, Action body)
        {
            try { body(); ok(name); }
            catch (Exception ex) { fail($"{name}: {ex.Message}"); }
        }
        var root = Path.Combine(Path.GetTempPath(), "ua-declelig-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        const string legacy = "project-file/0.4.2";            // the pinned extractor: no operation on the row
        const string capable = "project-file/0.0.0-synthetic"; // a SYNTHETIC qualifying extractor — UA knows no real one yet
        const string widget = "Example.Widget";
        var seq = 0;
        const string placeholder = "0000000000000000000000000000000000000001"; // the revision every scan of this suite is taken at unless a case says otherwise
        // one scanner row, byte-for-byte the pinned shape (properties are strings, identity is synthetic)
        string Row(string repo, string type, string file, int line, string pkg, Dictionary<string, string> props, string extractorId, string extractor, string? projectPath = null)
        {
            var p = new Dictionary<string, string>
            {
                ["dependencyGroup"] = type == "CentralPackageVersionDeclared" ? "PackageVersion" : type == "PackageProduced" ? "PackageProduced" : "PackageReference",
                ["dependencyScope"] = "runtime", ["ecosystem"] = "nuget", ["manifestKind"] = "csproj", ["package"] = pkg, ["packageManager"] = "nuget",
                ["packageName"] = pkg, ["sourceKind"] = "build-file", ["surfaceKind"] = "package-config", ["targetFramework"] = "",
            };
            foreach (var (k, v) in props) p[k] = v;
            return JsonSerializer.Serialize(new
            {
                factId = $"fact-{++seq:D20}", scanId = $"scan-{repo}", repo, commitSha = "0000000000000000000000000000000000000001", projectPath,
                factType = type, ruleId = "project.file.v1", evidenceTier = "Tier2Structural", sourceSymbol = (string?)null, targetSymbol = pkg,
                contractElement = (string?)null,
                evidence = new { filePath = file, startLine = line, endLine = line, snippetHash = (string?)null, extractorId, extractorVersion = extractor },
                properties = p,
            });
        }
        string Ref(string repo, string file, int line, string pkg, string version, string extractor, string manifestKind = "csproj", string? versionOverride = null, string? declaration = null)
        {
            var props = new Dictionary<string, string>();
            if (version.Length > 0) props["version"] = version;
            if (versionOverride is not null) props["versionOverride"] = versionOverride;
            if (manifestKind != "csproj") { props["manifestKind"] = manifestKind; props["sourceKind"] = "manifest"; }
            if (declaration is not null) props["syntheticDeclaration"] = declaration; // TEST-ONLY: the real contract is TraceMap #1026's to define
            return Row(repo, "PackageReferenced", file, line, pkg, props, manifestKind == "packages.config" ? "PackagesConfigExtractor" : "ProjectFileExtractor", extractor);
        }
        string Lock(string repo, string file, int line, string pkg, string resolved, string relation) => Row(repo, "PackageReferenced", file, line, pkg, new()
        {
            ["dependencyGroup"] = "lockfile", ["dependencyRelation"] = relation, ["lockfilePath"] = file, ["lockfileHash"] = "00000000000000000000000000000000",
            ["manifestKind"] = "packages.lock.json", ["resolvedVersion"] = resolved, ["sourceKind"] = "lockfile", ["targetFramework"] = "net8.0", ["version"] = resolved,
        }, "NuGetLockfileExtractor", "nuget-lockfile/0.1.0");
        string Pin(string repo, string file, int line, string pkg, string version) => Row(repo, "CentralPackageVersionDeclared", file, line, pkg, new() { ["manifestKind"] = "Directory.Packages.props", ["version"] = version }, "ProjectFileExtractor", legacy);
        string Produced(string repo, string file, int line, string pkg) => Row(repo, "PackageProduced", file, line, pkg, new() { ["packageIdProvenance"] = "declared", ["projectPath"] = file, ["version"] = "1.0.0" }, "ProjectFileExtractor", legacy, file);
        string Scan(string repo, params string[] rows)
        {
            var dir = Path.Combine(root, "scans", repo); Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "facts.ndjson"), rows);
            File.WriteAllText(Path.Combine(dir, "scan-manifest.json"), JsonSerializer.Serialize(new
            {
                scanId = $"scan-{repo}", repoName = repo, remoteUrl = (string?)null, branch = "main", commitSha = "0000000000000000000000000000000000000001",
                scannerVersion = "synthetic", analysisLevel = "Level1SemanticAnalysisReduced", buildStatus = "Succeeded",
                solutions = Array.Empty<string>(), projects = Array.Empty<string>(), targetFrameworks = Array.Empty<string>(), knownGaps = Array.Empty<string>(),
            }));
            return dir;
        }
        string ScanDir(string repo) => Path.Combine(root, "scans", repo);
        var allRepos = new[] { "app-orphan", "app-include-update", "app-include-locked", "app-transitive-locked", "app-cpm-orphan", "app-override-orphan", "app-include-qualified", "app-update-qualified", "app-include-update-qualified", "app-override-qualified", "app-two-projects", "app-include-update-locked", "legacy-pc", "app-orphan-core", "lib-producer" };
        // ---- the witnesses, from the real reproduction: Include and Update are the SAME row to the scanner ----
        Scan("app-orphan", Ref("app-orphan", "src/App.csproj", 6, widget, "1.0.0", legacy));                                   // an orphan Update (the row cannot say so)
        Scan("app-include-update", Ref("app-include-update", "src/App.csproj", 6, widget, "1.0.0", legacy), Ref("app-include-update", "src/App.csproj", 7, widget, "1.1.0", legacy));
        string Declared(string repo, string type, string projectPath, string property, string value, string? ecosystem = null) => JsonSerializer.Serialize(new
        {
            factId = $"fact-{++seq:D20}", scanId = $"scan-{repo}", repo, commitSha = placeholder, projectPath, factType = type, ruleId = "project.file.v1",
            evidenceTier = "Tier2Structural", sourceSymbol = (string?)null, targetSymbol = (string?)null, contractElement = (string?)null,
            evidence = new { filePath = projectPath, startLine = 1, endLine = 1, snippetHash = (string?)null, extractorId = "ProjectFileExtractor", extractorVersion = legacy },
            properties = ecosystem is null ? new Dictionary<string, string> { [property] = value } : new Dictionary<string, string> { [property] = value, ["ecosystem"] = ecosystem },
        });
        string ProjectAt(string repo, string path, string? ecosystem = null) => Declared(repo, "ProjectDeclared", path, "path", path, ecosystem);
        string Targets(string repo, string path, params string[] tfms) => string.Join("\n", tfms.Select(t => Declared(repo, "TargetFrameworkDeclared", path, "targetFramework", t)));
        Scan("app-include-locked", Ref("app-include-locked", "src/App.csproj", 6, widget, "1.0.0", legacy), Lock("app-include-locked", "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
            ProjectAt("app-include-locked", "src/App.csproj"), Targets("app-include-locked", "src/App.csproj", "net8.0")); // the lock file sits beside one declared project, for a target it declares
        Scan("app-include-update-locked", Ref("app-include-update-locked", "src/App.csproj", 6, widget, "1.0.0", legacy), Ref("app-include-update-locked", "src/App.csproj", 7, widget, "1.1.0", legacy), Lock("app-include-update-locked", "src/packages.lock.json", 5, widget, "1.1.0", "direct"),
            ProjectAt("app-include-update-locked", "src/App.csproj"), Targets("app-include-update-locked", "src/App.csproj", "net8.0")); // a real Include and the Update that supersedes it: one project, one lock row
        Scan("app-transitive-locked", Ref("app-transitive-locked", "src/App.csproj", 6, widget, "1.0.0", legacy), Lock("app-transitive-locked", "src/packages.lock.json", 5, widget, "1.0.0", "transitive")); // transitive is NOT direct consumption
        Scan("app-cpm-orphan", Ref("app-cpm-orphan", "src/App.csproj", 6, widget, "", legacy), Ref("app-cpm-orphan", "src/App.csproj", 7, "Example.Other", "", legacy),
            Pin("app-cpm-orphan", "Directory.Packages.props", 3, widget, "1.0.0"), Pin("app-cpm-orphan", "Directory.Packages.props", 4, "Example.Other", "2.0.0")); // versionless rows: the pin correlation is what would give them a version
        Scan("app-override-orphan", Ref("app-override-orphan", "src/App.csproj", 6, widget, "", legacy, versionOverride: "9.9.9"), Pin("app-override-orphan", "Directory.Packages.props", 3, widget, "1.0.0"));
        // ---- what DOES establish membership ----
        Scan("app-include-qualified", Ref("app-include-qualified", "src/App.csproj", 6, widget, "", capable, declaration: "include"), Pin("app-include-qualified", "Directory.Packages.props", 3, widget, "1.0.0"));
        Scan("app-include-update-qualified", Ref("app-include-update-qualified", "src/App.csproj", 6, widget, "1.0.0", capable, declaration: "include"), Ref("app-include-update-qualified", "src/App.csproj", 7, widget, "1.1.0", capable, declaration: "update")); // a real Include plus its Update
        Scan("app-override-qualified", Ref("app-override-qualified", "src/App.csproj", 6, widget, "", capable, versionOverride: "9.9.9", declaration: "include"));
        Scan("app-two-projects", Ref("app-two-projects", "src/A.csproj", 6, widget, "1.0.0", capable, declaration: "include"), Ref("app-two-projects", "src/B.csproj", 6, widget, "1.0.0", capable, declaration: "update")); // two projects: the Include in A establishes the repo's membership
        // ---- a capable scanner that says "update" is a modification site only, with nothing to modify ----
        Scan("app-update-qualified", Ref("app-update-qualified", "src/App.csproj", 6, widget, "9.9.9", capable, declaration: "update"));
        // ---- unrelated legacy formats keep working ----
        Scan("legacy-pc", Ref("legacy-pc", "src/packages.config", 3, "Example.Json", "12.0.3", legacy, "packages.config"));
        // ---- the producer-driven path ----
        Scan("app-orphan-core", Ref("app-orphan-core", "src/App.csproj", 6, "Example.Core", "1.0.0", legacy));
        Scan("lib-producer", Produced("lib-producer", "src/Widget.csproj", 4, widget), Produced("lib-producer", "src/Core.csproj", 4, "Example.Core"));
        var sidecars = Path.Combine(root, "sidecars"); Directory.CreateDirectory(sidecars);
        File.WriteAllText(Path.Combine(sidecars, "ownership.v0.json"), JsonSerializer.Serialize(new { schemaVersion = "ownership.v0", selfTeamId = "team-apps", ownerships = allRepos.Select(r => new { repo = r, team = "team-apps" }).ToArray() }));
        File.WriteAllText(Path.Combine(sidecars, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/example/lib-producer.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000001\",\"changes\":[ {\"id\":\"pkg-widget\",\"packageName\":\"Example.Widget\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"1.0.0\",\"newVersion\":\"2.0.0\"} ]}");
        // the integration point for the scanner's corrected contract, pointed at the synthetic extractor for this test only
        var priorDeclaration = Ingest.ExplicitDeclaration;
        int IngestInto(string outDir, params string[] repos)
        {
            Ingest.ExplicitDeclaration = (extractor, props) => extractor == capable && props is not null && props.TryGetValue("syntheticDeclaration", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            try
            {
                return Ingest.Run(repos.Select(ScanDir).ToArray(), outDir, Path.Combine(sidecars, "producer-evidence.v0.json"), Path.Combine(sidecars, "ownership.v0.json"), Path.Combine(sidecars, "delta.json"));
            }
            finally { Ingest.ExplicitDeclaration = priorDeclaration; }
        }
        string FixtureFor(params string[] repos)
        {
            var dir = Path.Combine(root, "fixtures", string.Join("+", repos)); Directory.CreateDirectory(dir);
            if (IngestInto(dir, repos.Length == 0 ? [.. allRepos] : repos) != 0) throw new Exception($"ingest exited non-zero ({string.Join("+", repos)})");
            return dir;
        }
        var fixture = FixtureFor();
        var readOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        PackageEvidence EvidenceOf(string dir) => JsonSerializer.Deserialize<PackageEvidence>(File.ReadAllText(Path.Combine(dir, "input", "package-evidence.v0.json")), readOpts) ?? throw new Exception("package-evidence missing");
        // "source=eligibility" for every row of one (repo, package), by constraint source — the row's whole shape
        string Shape(PackageEvidence evidence, string repo, string pkg) => string.Join(",", evidence.Facts.Where(f => f.Repo == repo && f.PackageId.Equals(pkg, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.ConstraintSource, StringComparer.Ordinal).ThenBy(f => f.Line ?? 0).Select(f => $"{f.ConstraintSource}={f.Eligibility ?? "ABSENT"}"));
        ScanCoverage? CoverageOf(PackageEvidence evidence, string repo) => evidence.ScanCoverage.FirstOrDefault(c => c.Repo == repo);

        Case("declaration-eligibility-ingest (an unqualified row is edit-site metadata: not a consumer, not a pin activator; membership needs an explicit declaration or a resolved direct dependency; packages.config unaffected)", () =>
        {
            var e = EvidenceOf(fixture);
            var bad = new List<string>();
            void Expect(string repo, string pkg, string want)
            {
                var got = Shape(e, repo, pkg);
                if (got != want) bad.Add($"{repo} x {pkg}: {got} (want {want})");
            }
            // the scanner could not state the operation, and nothing else speaks: unqualified — and no pin is activated by it
            Expect("app-orphan", widget, "Project=unqualified");
            Expect("app-include-update", widget, "Project=unqualified,Project=unqualified");
            Expect("app-cpm-orphan", widget, "Project=unqualified");
            Expect("app-cpm-orphan", "Example.Other", "Project=unqualified");
            Expect("app-override-orphan", widget, "VersionOverride=unqualified");
            Expect("app-transitive-locked", widget, "Project=unqualified");                                  // a transitive resolution is not direct consumption
            Expect("app-orphan-core", "Example.Core", "Project=unqualified");
            Expect("app-update-qualified", widget, "Project=unqualified");                                   // a capable scanner says: modification site only
            // membership established: an explicit declaration, or an independent resolved DIRECT dependency
            Expect("app-include-locked", widget, "Project=corroborated");
            Expect("app-include-update-locked", widget, "Project=corroborated,Project=corroborated");                // a real Include and the Update that supersedes it, in one project: both rows are the project's own
            Expect("app-include-qualified", widget, "Directory.Packages.props=derived,Project=declared");
            Expect("app-include-update-qualified", widget, "Project=declared,Project=corroborated");        // the Include carries the repo's membership; its Update is a site
            Expect("app-override-qualified", widget, "VersionOverride=declared");
            Expect("app-two-projects", widget, "Project=declared,Project=unqualified");                            // two projects: the Include in A establishes the repository; it never qualifies B's Update
            Expect("legacy-pc", "Example.Json", "packages.config=declared");                                 // packages.config has no modification operation
            // the diagnostic: one per repo, never silent — and no "constraint not evidenced" gap for a row that is not consumer evidence
            var orphanCoverage = CoverageOf(e, "app-orphan");
            if (orphanCoverage is null || orphanCoverage.Status != "gaps" || orphanCoverage.Gaps.Count != 1
                || !orphanCoverage.Gaps[0].Contains("cannot establish consumption", StringComparison.Ordinal) || !orphanCoverage.Gaps[0].Contains(widget, StringComparison.Ordinal)
                || !orphanCoverage.Gaps[0].Contains(legacy, StringComparison.Ordinal))
                bad.Add($"app-orphan coverage must carry ONE not-qualified diagnostic naming the package and the extractor (got {orphanCoverage?.Status}: [{string.Join(" | ", orphanCoverage?.Gaps ?? [])}])");
            var cpmCoverage = CoverageOf(e, "app-cpm-orphan");
            if (cpmCoverage is null || cpmCoverage.Gaps.Count != 1 || cpmCoverage.Gaps[0].Contains("constraint not evidenced", StringComparison.Ordinal))
                bad.Add($"app-cpm-orphan must carry only the not-qualified diagnostic, no constraint gap (got [{string.Join(" | ", cpmCoverage?.Gaps ?? [])}])");
            if (cpmCoverage is not null && !(cpmCoverage.Notes ?? []).Any(n => n.Contains("unused central pin skipped: Example.Widget", StringComparison.Ordinal)))
                bad.Add($"the pin the orphan row used to activate must read as unused (notes: [{string.Join(" | ", cpmCoverage?.Notes ?? [])}])");
            foreach (var clean in new[] { "app-include-qualified", "app-include-locked", "app-include-update-locked", "legacy-pc" })
                if (CoverageOf(e, clean) is { Status: not "complete" } c) bad.Add($"{clean} has no unqualified row and must stay complete (got {c.Status}: [{string.Join(" | ", c.Gaps)}])");
            if (CoverageOf(e, "app-two-projects") is not { Status: "gaps" } siblingCoverage || !siblingCoverage.Gaps.Any(g => g.Contains("cannot establish consumption", StringComparison.Ordinal) && g.Contains(widget, StringComparison.Ordinal)))
                bad.Add($"B's Update must leave its repository's coverage open with the not-qualified diagnostic (got {CoverageOf(e, "app-two-projects")?.Status}: [{string.Join(" | ", CoverageOf(e, "app-two-projects")?.Gaps ?? [])}])");
            if (bad.Count > 0) throw new Exception($"{bad.Count} ingest check(s) wrong: " + string.Join("; ", bad));
        });

        Plan PlanOf(string dir) => LoadEngine(dir).BuildPlan();
        string ClassOf(Plan plan, string repo) => plan.Repos.FirstOrDefault(r => r.Repo == repo)?.Classification ?? "(absent)";

        Case("declaration-eligibility-plan (an unqualified row adds neither rule b nor the producer-driven rule, and the plan says so; a declared or corroborated row still does)", () =>
        {
            var plan = PlanOf(fixture);
            var bad = new List<string>();
            foreach (var repo in new[] { "app-orphan", "app-include-update", "app-cpm-orphan", "app-override-orphan", "app-update-qualified", "app-orphan-core" })
            {
                if (ClassOf(plan, repo) == "affected") bad.Add($"{repo} must NOT be affected from an unqualified row (got affected)");
                if (ClassOf(plan, repo) == "not-affected") bad.Add($"{repo} lost a declaration it cannot qualify: that is unknown, never clean not-affected");
            }
            // a transitive lock row is independent evidence the defect never touched: the transitive rule still applies, the direct one does not
            var transitive = plan.Repos.FirstOrDefault(r => r.Repo == "app-transitive-locked");
            if (transitive is null || transitive.Classification != "affected" || transitive.Reasons.Any(r => r.Contains("direct reference to", StringComparison.Ordinal)))
                bad.Add($"app-transitive-locked must be affected through its transitive resolution only (got {transitive?.Classification}: {string.Join(" | ", transitive?.Reasons ?? [])})");
            foreach (var repo in new[] { "app-include-locked", "app-include-qualified", "app-include-update-qualified", "app-override-qualified", "app-two-projects", "lib-producer" })
                if (ClassOf(plan, repo) != "affected") bad.Add($"{repo} must be affected (got {ClassOf(plan, repo)})");
            var qualified = plan.Repos.FirstOrDefault(r => r.Repo == "app-two-projects");
            if (qualified is null || !qualified.Reasons.Any(r => r.Contains("direct reference to Example.Widget", StringComparison.Ordinal))) bad.Add($"a declared row must carry the direct-reference reason (got {string.Join(" | ", qualified?.Reasons ?? [])})");
            // the uncertainty: every repo holding an unqualified row naming the target is named, with the fix
            foreach (var (repo, pkg) in new[] { ("app-orphan", widget), ("app-cpm-orphan", widget), ("app-orphan-core", "Example.Core") })
            {
                var gap = plan.Uncertainty.Gaps.FirstOrDefault(g => g.Subject.StartsWith($"{repo} declaration", StringComparison.Ordinal));
                if (gap is null || !gap.Detail.Contains(pkg, StringComparison.Ordinal) || !gap.Detail.Contains("cannot establish consumption", StringComparison.Ordinal) || !gap.Detail.Contains("rescan", StringComparison.OrdinalIgnoreCase))
                    bad.Add($"the plan must carry a not-qualified uncertainty for {repo} naming {pkg} and the rescan (got {gap?.Subject}: {gap?.Detail})");
            }
            if (plan.Uncertainty.Gaps.Any(g => g.Subject.StartsWith("app-include-qualified declaration", StringComparison.Ordinal) || g.Subject.StartsWith("app-include-locked declaration", StringComparison.Ordinal)))
                bad.Add("a declared or corroborated row raises no uncertainty");
            if (bad.Count > 0) throw new Exception($"{bad.Count} plan check(s) wrong: " + string.Join("; ", bad));
        });

        // ---- apply: the files are the proof. The locator accepts Include= and Update= alike (correct for a real
        // site); what stops the edit is that an unqualified row never reaches the manifest ----
        string[] Csproj(params string[] refs) => ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <ItemGroup>", .. refs.Select(r => $"    {r}"), "  </ItemGroup>", "</Project>", ""];
        // central package management is ON, as a restorable repository has it: NuGet reads the switch wherever the
        // evaluation sets it, so it stands after the pins and the pins keep their lines
        string[] Pins() => ["<Project>", "  <ItemGroup>", $"    <PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />", "  </ItemGroup>", "  <PropertyGroup>", "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>", "  </PropertyGroup>", "</Project>", ""];
        string Checkout(string repo, params (string Rel, string[] Lines)[] files)
        {
            var dir = Path.Combine(root, "checkouts", repo);
            if (Directory.Exists(dir)) Directory.Delete(dir, true); // a fresh checkout: nothing from an earlier call survives
            Directory.CreateDirectory(dir);
            foreach (var (rel, lines) in files) { var full = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllLines(full, lines); }
            // a checkout of this suite is a plain directory: it binds as an immutable tree at the revision the scans name
            CheckoutBinding.WriteSnapshotDescriptor(dir, repo, "0000000000000000000000000000000000000001");
            return dir;
        }
        List<(string Action, string Edits, string? Note)> Units(string repo, params (string Rel, string[] Lines)[] files)
        {
            var perRepo = FixtureFor(repo, "lib-producer"); // one checkout maps one repo's edits (the apply contract)
            var outDir = Path.Combine(root, "apply", repo); Directory.CreateDirectory(outDir);
            var rc = 0; var error = "";
            error = StderrOf(() => rc = Apply.Run(perRepo, Checkout(repo, files), outDir));
            if (rc != 0) throw new Exception($"apply exited {rc} for {repo}: {error.Trim()}");
            var doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(outDir, "apply.v1.json")));
            return doc.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == repo)
                .Select(u => (u.GetProperty("action").GetString() ?? "",
                              u.TryGetProperty("edits", out var ed) ? string.Join(" ; ", ed.EnumerateArray().Select(e => $"{u.GetProperty("repo").GetString()}|{e.GetProperty("path").GetString()}|{e.GetProperty("line").GetInt32()}|{e.GetProperty("oldVersion").GetString()}->{e.GetProperty("newVersion").GetString()}")) : "",
                              u.TryGetProperty("note", out var n) ? n.GetString() : null)).ToList();
        }
        List<string> Edits(string repo, params (string Rel, string[] Lines)[] files) => Units(repo, files).SelectMany(u => u.Edits.Length > 0 ? u.Edits.Split(" ; ") : Array.Empty<string>()).ToList();
        string? NoteOf(string repo, params (string Rel, string[] Lines)[] files) => Units(repo, files).Select(u => u.Note).Where(n => n is not null).FirstOrDefault();
        var pins = Pins();

        Case("declaration-eligibility-apply (an unqualified row authorizes no edit — csproj, VersionOverride or the pin it used to activate; a declared or corroborated site is edited only when it owns the version: the checkout establishes a site the scan did not state, and a superseded site is kept and named)", () =>
        {
            var bad = new List<string>();
            void Expect(string repo, string want, params (string Rel, string[] Lines)[] files)
            {
                try { var got = string.Join(" ; ", Edits(repo, files)); if (got != want) bad.Add($"{repo}: [{got}] (want [{want}])"); }
                catch (Exception ex) { bad.Add($"{repo}: {ex.Message}"); }
            }
            void ExpectNote(string repo, string text, params (string Rel, string[] Lines)[] files)
            {
                try { var note = NoteOf(repo, files) ?? ""; if (!note.Contains(text, StringComparison.Ordinal)) bad.Add($"{repo}: note [{note}] must name [{text}]"); }
                catch (Exception ex) { bad.Add($"{repo}: {ex.Message}"); }
            }
            Expect("app-orphan", "", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
            Expect("app-include-update", "", ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />")));
            Expect("app-cpm-orphan", "", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" />")), ("Directory.Packages.props", pins));
            Expect("app-override-orphan", "", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" VersionOverride=\"9.9.9\" />")), ("Directory.Packages.props", pins));
            Expect("app-update-qualified", "", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"9.9.9\" />")));
            Expect("app-orphan-core", "", ("src/App.csproj", Csproj("<PackageReference Update=\"Example.Core\" Version=\"1.0.0\" />")));
            // what does establish membership still owns a site — the pin edit for a declared versionless reference
            Expect("app-include-qualified", "app-include-qualified|Directory.Packages.props|3|1.0.0->2.0.0", ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" />")), ("Directory.Packages.props", pins));
            // a lock row corroborates the reference and says nothing about the site. The scan did not state the operation, so the
            // checkout does: an Update with no declaration in effect where it is evaluated edits nothing — refused, and named
            Expect("app-include-locked", "", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
            ExpectNote("app-include-locked", "no declaration of the package is in effect where the Update at src/App.csproj:6 is evaluated", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
            // the same evidence over a checkout that declares the reference: the Include is the site, and it is edited
            Expect("app-include-locked", "app-include-locked|src/App.csproj|6|1.0.0->2.0.0", ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />")));
            // an Update is a site when the base declaration is found: earlier in the same project file, or in the Directory.Build.props it imports
            string[] updateOverLocalBase(string version) => ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <ItemGroup><PackageReference Include=\"" + widget + "\" /></ItemGroup>", "  <ItemGroup><PackageReference Update=\"" + widget + "\" Version=\"" + version + "\" /></ItemGroup>", "</Project>", ""];
            Expect("app-include-locked", "app-include-locked|src/App.csproj|6|1.0.0->2.0.0", ("src/App.csproj", updateOverLocalBase("1.0.0")));
            Expect("app-include-locked", "app-include-locked|src/App.csproj|6|1.0.0->2.0.0", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")), ("Directory.Build.props", ["<Project>", "  <ItemGroup>", $"    <PackageReference Include=\"{widget}\" />", "  </ItemGroup>", "</Project>", ""]));
            // a project that imports something ua cannot follow is not guessed at
            string[] updateWithUnfollowedImport = ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <Import Project=\"other.props\" />", "  <PackageReference Update=\"" + widget + "\" Version=\"1.0.0\" />", "</Project>", ""];
            Expect("app-include-locked", "", ("src/App.csproj", updateWithUnfollowedImport));
            ExpectNote("app-include-locked", "an import that is not in the checkout at the evidence revision (src/other.props)", ("src/App.csproj", updateWithUnfollowedImport));
            // stale evidence: the scan holds one row, the checkout holds a later Update that supersedes it — never edited on the
            // scan's word, and the run refuses: the site the project resolves through is one the evidence holds no row for
            try { Edits("app-include-locked", ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />"))); bad.Add("a later Update the scan holds no row for was not refused"); }
            catch (Exception ex)
            {
                if (!ex.Message.Contains("exited 6", StringComparison.Ordinal) || !ex.Message.Contains("stale evidence: the site src/App.csproj:7 1.1.0 that src/App.csproj resolves Example.Widget through is not in the evidence", StringComparison.Ordinal))
                    bad.Add($"a later Update the scan holds no row for must refuse the run by name (got {ex.Message})");
            }
            // one project resolves the package through ONE site — the Update that supersedes the Include. It is the site edited; the Include is kept and named
            Expect("app-include-update-qualified", "app-include-update-qualified|src/App.csproj|7|1.1.0->2.0.0",
                ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />")));
            ExpectNote("app-include-update-qualified", "not edited: src/App.csproj:6 1.0.0 — src/App.csproj resolves Example.Widget through src/App.csproj:7, not here",
                ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />")));
            Expect("app-include-update-locked", "app-include-update-locked|src/App.csproj|7|1.1.0->2.0.0",
                ("src/App.csproj", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />")));
            if (bad.Count > 0) throw new Exception($"{bad.Count} apply check(s) wrong: " + string.Join("; ", bad));
        });

        Case("declaration-eligibility-graph (no declared edge from an unqualified row; an explicit unknown instead — declared and corroborated rows still emit)", () =>
        {
            var graph = JsonSerializer.Deserialize<JsonElement>(Graph.Write(Graph.Build(LoadEngine(fixture), fixture)));
            bool DeclaredFrom(string repo, string pkg) => graph.GetProperty("dependencies").EnumerateArray()
                .Any(d => d.GetProperty("relation").GetString() == "declared" && d.GetProperty("from").GetProperty("repo").GetString() == repo && d.GetProperty("to").GetProperty("packageId").GetString() == pkg);
            var unknowns = graph.GetProperty("unknowns").EnumerateArray().ToList();
            bool UnknownFor(string repo, string pkg) => unknowns.Any(u => u.GetProperty("kind").GetString() == "declaration-unqualified" && u.GetProperty("subject").GetString() == repo
                && u.GetProperty("packages").EnumerateArray().Any(p => p.GetString() == pkg) && u.GetProperty("detail").GetString()!.Contains(pkg, StringComparison.Ordinal));
            var bad = new List<string>();
            foreach (var (repo, pkg) in new[] { ("app-orphan", widget), ("app-include-update", widget), ("app-cpm-orphan", widget), ("app-override-orphan", widget), ("app-transitive-locked", widget), ("app-update-qualified", widget), ("app-orphan-core", "Example.Core") })
            {
                if (DeclaredFrom(repo, pkg)) bad.Add($"a declared edge from the unqualified row {repo} -> {pkg}");
                if (!UnknownFor(repo, pkg)) bad.Add($"no declaration-unqualified unknown for {repo} naming {pkg} in its packages member");
            }
            // the member belongs to this kind alone, and the kind has one unknown per repository — a consumer reads it without prose
            if (unknowns.Any(u => u.GetProperty("kind").GetString() != "declaration-unqualified" && u.TryGetProperty("packages", out _))) bad.Add("packages belongs to declaration-unqualified alone");
            var unqualifiedSubjects = unknowns.Where(u => u.GetProperty("kind").GetString() == "declaration-unqualified").Select(u => u.GetProperty("subject").GetString()).ToList();
            if (unqualifiedSubjects.Distinct().Count() != unqualifiedSubjects.Count) bad.Add("one declaration-unqualified unknown per repository");
            if (!DeclaredFrom("app-include-qualified", widget) || !DeclaredFrom("app-include-locked", widget) || !DeclaredFrom("app-include-update-qualified", widget) || !DeclaredFrom("legacy-pc", "Example.Json"))
                bad.Add("a declared or corroborated row must still emit its declared edge");
            foreach (var clean in new[] { "app-include-qualified", "app-include-locked", "app-include-update-qualified", "app-include-update-locked", "legacy-pc", "lib-producer" })
                if (unknowns.Any(u => u.GetProperty("kind").GetString() == "declaration-unqualified" && u.GetProperty("subject").GetString() == clean)) bad.Add($"{clean} has no unqualified row and must raise no such unknown");
            if (!unknowns.Any(u => u.GetProperty("kind").GetString() == "declaration-unqualified" && u.GetProperty("subject").GetString() == "app-two-projects" && u.GetProperty("packages").EnumerateArray().Any(x => x.GetString() == widget)))
                bad.Add("B's unqualified Update must raise the declaration-unqualified unknown naming the package — A's Include in the same repository does not absorb it");
            if (bad.Count > 0) throw new Exception($"{bad.Count} graph check(s) wrong: " + string.Join("; ", bad));
        });

        Case("declaration-eligibility-reader (a file a pre-qualification ingest wrote — no eligibility on any row — reads fail-closed; operator-authored evidence is unchanged)", () =>
        {
            // take the qualified fixture and strip the member from every row: that IS what an older ingest wrote
            var node = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture, "input", "package-evidence.v0.json")))!.AsObject();
            foreach (var f in node["facts"]!.AsArray()) f!["eligibility"] = null;
            string Rewritten(string name, string source)
            {
                var dir = Path.Combine(root, "readers", name); Directory.CreateDirectory(Path.Combine(dir, "input"));
                foreach (var file in new[] { "producer-evidence.v0.json", "ownership.v0.json", "delta.json" }) File.Copy(Path.Combine(fixture, "input", file), Path.Combine(dir, "input", file));
                node["source"] = source;
                File.WriteAllText(Path.Combine(dir, "input", "package-evidence.v0.json"), node.ToJsonString());
                return dir;
            }
            var stale = Rewritten("stale", Eligibility.ScannerSource);
            var authored = Rewritten("authored", "fixture-declared");
            var bad = new List<string>();
            foreach (var repo in new[] { "app-orphan", "app-include-locked", "app-include-qualified", "app-cpm-orphan" })
            {
                var stalePlan = PlanOf(stale);
                if (ClassOf(stalePlan, repo) == "affected") bad.Add($"scanner output without eligibility: {repo} must not be affected (re-ingest is the repair)");
                if (!stalePlan.Uncertainty.Gaps.Any(g => g.Subject.StartsWith($"{repo} declaration", StringComparison.Ordinal))) bad.Add($"scanner output without eligibility: {repo} must still be named in the uncertainty");
            }
            var authoredPlan = PlanOf(authored);
            foreach (var repo in new[] { "app-orphan", "app-include-locked", "app-include-qualified", "app-cpm-orphan" })
                if (ClassOf(authoredPlan, repo) != "affected") bad.Add($"operator-authored evidence keeps its meaning: {repo} must be affected (got {ClassOf(authoredPlan, repo)})");
            if (bad.Count > 0) throw new Exception($"{bad.Count} reader check(s) wrong: " + string.Join("; ", bad));
        });

        Case("declaration-eligibility-reports (nothing disappears: drift and audit keep the row as unclassified, never compare it — in either direction — and keep the site's spelling; ua update refuses it; the sweep, the estate view and the compat-cache join name the repository they leave out; the repository stays on the engine's map)", () =>
        {
            var bad = new List<string>();
            static IEnumerable<JsonElement> PackagesOf(JsonElement doc) => doc.GetProperty("packages").EnumerateArray();
            static IEnumerable<JsonElement> InstallationsOf(IEnumerable<JsonElement> packages) => packages.SelectMany(p => p.GetProperty("findings").EnumerateArray()).SelectMany(f => f.GetProperty("installations").EnumerateArray());
            void Want(string label, string got, string want) { if (got != want) bad.Add($"{label}: [{got}] (want [{want}])"); }
            string Quiet(Action body) // the readers below say on stderr what they left out; that is part of what is asserted
            {
                var prior = Console.Error; var sw = new StringWriter();
                try { Console.SetError(sw); body(); }
                finally { Console.SetError(prior); }
                return sw.ToString();
            }
            // ---- drift: an installation, never a comparison — not behind at 1.0.0, not ahead at 9.9.9 over a 2.0.0 feed ----
            var feed = Path.Combine(root, "feed.json");
            File.WriteAllText(feed, JsonSerializer.Serialize(new { schemaVersion = "feed-versions.v1", source = "operator-provided", packages = new[] { new { packageId = widget, version = "2.0.0" } } }));
            var driftPackages = PackagesOf(JsonSerializer.Deserialize<JsonElement>(Drift.Run(fixture, feed, null, null).Item2!)).ToList();
            var driftRows = driftPackages.Where(p => p.GetProperty("packageId").GetString() == widget).SelectMany(p => p.GetProperty("installations").EnumerateArray()).ToList();
            string DriftStatus(string repo, string version) => string.Join(",", driftRows.Where(i => i.GetProperty("repo").GetString() == repo && i.GetProperty("version").GetString() == version).Select(i => $"{i.GetProperty("evidence")}/{i.GetProperty("status")}"));
            Want("drift app-orphan 1.0.0", DriftStatus("app-orphan", "1.0.0"), "declaration-unqualified/unclassified");
            Want("drift app-override-orphan 9.9.9", DriftStatus("app-override-orphan", "9.9.9"), "declaration-unqualified/unclassified");
            Want("drift app-update-qualified 9.9.9", DriftStatus("app-update-qualified", "9.9.9"), "declaration-unqualified/unclassified");
            Want("drift app-include-locked 1.0.0", DriftStatus("app-include-locked", "1.0.0"), "lockfile/behind");
            Want("drift app-override-qualified 9.9.9", DriftStatus("app-override-qualified", "9.9.9"), "declared-pin/ahead");
            Want("drift app-transitive-locked 1.0.0", DriftStatus("app-transitive-locked", "1.0.0"), "lockfile/behind"); // resolved evidence stands on its own
            // ---- audit: the same, against advisories fixed in 2.0.0 — neither affected at 1.0.0 nor clean at 9.9.9 ----
            var advisories = Path.Combine(root, "advisories.json");
            File.WriteAllText(advisories, JsonSerializer.Serialize(new { schemaVersion = "advisory-versions.v1", source = "operator-provided", asOf = "2026-12-19", advisories = new[]
            {
                new { advisoryId = "GHSA-ex-0001", packageId = widget, ecosystem = "NuGet", fixedIn = "2.0.0", severity = "high" },
                new { advisoryId = "GHSA-ex-0002", packageId = "Example.Core", ecosystem = "NuGet", fixedIn = "2.0.0", severity = "high" },
            } }));
            var (auditText, auditRc) = Audit.Run(fixture, advisories);
            if (auditRc != 0 || auditText is null) throw new Exception($"audit exited {auditRc}");
            var auditPackages = PackagesOf(JsonSerializer.Deserialize<JsonElement>(auditText)).ToList();
            string AuditStatus(string pkg, string repo, string version) => string.Join(",", auditPackages.Where(p => p.GetProperty("packageId").GetString() == pkg)
                .SelectMany(p => p.GetProperty("findings").EnumerateArray()).SelectMany(f => f.GetProperty("installations").EnumerateArray())
                .Where(i => i.GetProperty("repo").GetString() == repo && i.GetProperty("version").GetString() == version).Select(i => $"{i.GetProperty("evidence")}/{i.GetProperty("status")}"));
            Want("audit app-orphan 1.0.0", AuditStatus(widget, "app-orphan", "1.0.0"), "declaration-unqualified/unclassified");
            Want("audit app-override-orphan 9.9.9", AuditStatus(widget, "app-override-orphan", "9.9.9"), "declaration-unqualified/unclassified");
            Want("audit app-include-locked 1.0.0", AuditStatus(widget, "app-include-locked", "1.0.0"), "lockfile/affected");
            Want("audit app-override-qualified 9.9.9", AuditStatus(widget, "app-override-qualified", "9.9.9"), "declared-pin/not-affected");
            // Example.Core is seen ONLY through an unqualified site (no resolved row anywhere): still reported, in its site's spelling
            Want("audit app-orphan-core 1.0.0", AuditStatus("Example.Core", "app-orphan-core", "1.0.0"), "declaration-unqualified/unclassified");
            foreach (var (report, ids) in new[] { ("drift", driftPackages.Select(p => p.GetProperty("packageId").GetString()).ToList()), ("audit", auditPackages.Select(p => p.GetProperty("packageId").GetString()).ToList()) })
                if (!ids.Contains("Example.Core") || ids.Contains("example.core")) bad.Add($"a package seen only through an unqualified row must keep its site spelling in {report} ({string.Join(",", ids)})");
            foreach (var row in driftRows.Concat(InstallationsOf(auditPackages)).Where(i => i.GetProperty("evidence").GetString() == Eligibility.UnqualifiedPinEvidence))
                if (row.GetProperty("reason").GetString() != Eligibility.UnqualifiedPinReason) bad.Add("a declaration-unqualified row must carry the one pinned reason");
            // ---- ua update: a targeted update of such a repository says why there is nothing to move ----
            (int Rc, string Stderr) Update(string repo)
            {
                int rc = 0;
                var err = Quiet(() => rc = Upgrade.Update(new Upgrade.UpdateOptions(fixture, repo, Path.Combine(root, "no-checkouts"), Path.Combine(root, "unused-cache"), null, null, false, null, false)).Rc);
                return (rc, err);
            }
            var refused = Update("app-orphan");
            if (refused.Rc == 0 || !refused.Stderr.Contains("unqualified declaration", StringComparison.Ordinal)) bad.Add($"ua update must refuse a repository whose every row is unqualified (rc {refused.Rc}: {refused.Stderr.Trim()})");
            if (Update("app-include-locked").Stderr.Contains("unqualified declaration", StringComparison.Ordinal)) bad.Add("ua update must not refuse a corroborated repository as unqualified");
            // ---- the compat-cache join: usage is what live rows say, and the repository not counted is named ----
            var cacheDir = Path.Combine(root, "join-cache");
            var joinErr = Quiet(() => Upgrade.Join(cacheDir, fixture));
            if (!joinErr.Contains("app-orphan", StringComparison.Ordinal)) bad.Add($"the join must name the repository it did not count ({joinErr.Trim()})");
            var joined = CompatCache.Load(cacheDir, widget) ?? throw new Exception("the join wrote no cache file for the target");
            foreach (var live in new[] { "app-include-locked", "app-include-qualified", "app-two-projects" })
                if (!joined.UsedByRepos.Contains(live)) bad.Add($"the compat-cache join lost a live consumer: {live}");
            foreach (var dead in new[] { "app-orphan", "app-cpm-orphan", "app-override-orphan", "app-update-qualified", "app-include-update" })
                if (joined.UsedByRepos.Contains(dead) || joined.UsedVersions.Values.Any(v => v.Contains(dead))) bad.Add($"the compat-cache join counted an unqualified row as usage: {dead}");
            // ---- the upgrade-plan layer's two drivers: the estate view and the sweep name what they leave out ----
            string? viewText = null;
            var viewErr = Quiet(() => viewText = Upgrade.View(new Upgrade.ViewOptions(fixture, Path.Combine(root, "unused-cache"), null, null, null)).Text);
            if (viewText is null) bad.Add("the estate view produced no document");
            else
            {
                if (!viewErr.Contains("app-orphan", StringComparison.Ordinal) || !viewErr.Contains("not in this view", StringComparison.Ordinal)) bad.Add($"the estate view must name the repository it left out ({viewErr.Trim()})");
                using var viewDoc = JsonDocument.Parse(viewText);
                if (viewDoc.RootElement.GetProperty("groups").EnumerateObject().SelectMany(g => g.Value.EnumerateArray()).Any(row => row.GetProperty("repos").EnumerateArray().Any(r => r.GetString() == "app-orphan")))
                    bad.Add("the estate view must not present an unqualified row as a pin of its repository");
            }
            List<string> swept = [];
            Quiet(() => swept = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(fixture, Path.Combine(root, "no-checkouts"), Path.Combine(root, "unused-cache"), null, null, false, Path.Combine(root, "all-max"))).Skipped);
            if (!swept.Any(s => s.StartsWith("app-orphan (no live pin", StringComparison.Ordinal) && s.Contains("unqualified declaration", StringComparison.Ordinal)))
                bad.Add($"the sweep must name the repository it has nothing to move ({string.Join(" | ", swept)})");
            // ---- the engine's map: a repository is scanned whether or not its rows establish membership ----
            if (!LoadEngine(fixture).AllReposView().Contains("app-orphan")) bad.Add("a repository whose every row is unqualified left the engine's map");
            var (packetText, packetRc) = Packet.Run(fixture, 1);
            if (packetRc != 0 || packetText is null) throw new Exception($"export-packet exited {packetRc}");
            var sourceRefs = JsonSerializer.Deserialize<JsonElement>(packetText).GetProperty("sourceContext").GetProperty("sourceRefs").EnumerateArray().Select(x => x.GetString()).ToList();
            if (!sourceRefs.Contains("scan:app-orphan")) bad.Add($"the task packet dropped a scanned repository from its source refs ({string.Join(",", sourceRefs)})");
            var (manifestText, _, manifestRc) = Manifest.Run(fixture);
            if (manifestRc != 0 || manifestText is null) throw new Exception($"export-campaign exited {manifestRc}");
            var estateRepos = JsonSerializer.Deserialize<JsonElement>(manifestText).GetProperty("estate").GetProperty("repos").EnumerateArray().Select(x => x.GetString()).ToList();
            if (!estateRepos.Contains("app-orphan")) bad.Add($"the campaign manifest dropped a scanned repository from the estate ({string.Join(",", estateRepos)})");
            if (bad.Count > 0) throw new Exception($"{bad.Count} report check(s) wrong: " + string.Join("; ", bad));
        });
        // ---- TraceMap #1026 as draft PR #1036 proposes it (project-file/0.5.0). PROVISIONAL: keyed to that head — the merged contract
        // must be requalified. Nothing here stubs the predicate: every row is the draft's shape and goes through the production rule. ----
        Case("contract-1036 (a declaration the draft states qualifies; an operation kept for audit is never a consumer and never disappears; the owner is not the site; corroboration is per project and target; another ecosystem's delta is refused; the site that owns the version is the site edited; two snapshots of one repository read together keep the row that states more)", () =>
        {
            const string draft = Eligibility.StatingExtractor;
            var bad = new List<string>();
            void Want(string what, string got, string want) { if (got != want) bad.Add($"{what}: [{got}] (want [{want}])"); }
            const string sha = "0000000000000000000000000000000000000001";
            static Dictionary<string, string> Merged(Dictionary<string, string> into, Dictionary<string, string> from) { foreach (var kv in from) into[kv.Key] = kv.Value; return into; }
            Dictionary<string, string> Version(string version, string? versionOverride = null) => version.Length == 0 && versionOverride is null ? new() : versionOverride is null ? new() { ["version"] = version } : new() { ["versionOverride"] = versionOverride };
            // a project PackageReference the draft states: owner (projectPath) and site (evidence.filePath) may differ
            string StatedRef(string repo, string site, int line, string pkg, string version, string projectPath, string extractor = draft, string eligibility = "declared") =>
                Row(repo, "PackageReferenced", site, line, pkg, Merged(new Dictionary<string, string> { ["operation"] = "Include", ["declarationEligibility"] = eligibility, ["dependencyScope"] = "unknown", ["effectiveVersionStatus"] = "unknown", ["editAuthority"] = "unknown", ["operationOrder"] = "0" }, Version(version)), "ProjectFileExtractor", extractor, projectPath);
            // an operation the draft keeps for audit only: its own fact type, no target symbol, a reason
            string Op(string repo, string site, int line, string pkg, string operation, string reason, string version = "", string? versionOverride = null, string projectPath = "") =>
                Row(repo, "NuGetPackageOperation", site, line, pkg, Merged(new Dictionary<string, string> { ["operation"] = operation, ["declarationEligibility"] = "unqualified", ["reason"] = reason, ["dependencyScope"] = "unknown", ["effectiveVersionStatus"] = "unknown", ["editAuthority"] = "unknown", ["operationOrder"] = "1" }, Version(version, versionOverride)), "ProjectFileExtractor", draft, projectPath.Length > 0 ? projectPath : null);
            string Fact(string repo, string type, string projectPath, string property, string value) => JsonSerializer.Serialize(new
            {
                factId = $"fact-{++seq:D20}", scanId = $"scan-{repo}", repo, commitSha = sha, projectPath, factType = type, ruleId = "project.file.v1",
                evidenceTier = "Tier2Structural", sourceSymbol = (string?)null, targetSymbol = (string?)null, contractElement = (string?)null,
                evidence = new { filePath = projectPath, startLine = 1, endLine = 1, snippetHash = (string?)null, extractorId = "ProjectFileExtractor", extractorVersion = draft },
                properties = new Dictionary<string, string> { [property] = value },
            });
            string Project(string repo, string path) => Fact(repo, "ProjectDeclared", path, "path", path);
            string Framework(string repo, string path, string tfm) => Fact(repo, "TargetFrameworkDeclared", path, "targetFramework", tfm);
            string LockTf(string repo, string file, string tfm) => Row(repo, "PackageReferenced", file, 5, widget, new Dictionary<string, string>
            {
                ["dependencyGroup"] = "lockfile", ["dependencyRelation"] = "direct", ["lockfilePath"] = file, ["lockfileHash"] = "00000000000000000000000000000000",
                ["manifestKind"] = "packages.lock.json", ["resolvedVersion"] = "1.0.0", ["sourceKind"] = "lockfile", ["targetFramework"] = tfm, ["version"] = "1.0.0",
            }, "NuGetLockfileExtractor", "nuget-lockfile/0.1.0");
            // ---- the repositories: a lock file sits in its project's own directory, as NuGet writes it ----
            Scan("t-plain", StatedRef("t-plain", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj"));                                     // a real Include and no lockfile: a consumer on the scan's own word
            Scan("t-patch", StatedRef("t-patch", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj", "project-file/0.5.1"));
            Scan("t-future", StatedRef("t-future", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj", "project-file/0.5.2"));
            Scan("t-patch-guard", StatedRef("t-patch-guard", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj", "project-file/0.5.1", "unqualified"));
            Scan("t-old", StatedRef("t-old", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj", legacy));                                 // the same site under the pinned extractor: still unqualified
            Scan("t-guard", StatedRef("t-guard", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj", draft, "unqualified"));               // stated, and not qualified by the scan
            Scan("t-import", StatedRef("t-import", "Directory.Build.props", 3, widget, "", "src/Api/Api.csproj"), StatedRef("t-import", "Directory.Build.props", 3, widget, "", "src/Worker/Worker.csproj"),
                Pin("t-import", "Directory.Packages.props", 6, widget, "1.0.0"));                                                             // one shared declaration, two owning projects, one pin
            Scan("t-sibling", Project("t-sibling", "src/A/A.csproj"), Framework("t-sibling", "src/A/A.csproj", "net8.0"), Project("t-sibling", "src/B/B.csproj"),
                Ref("t-sibling", "src/A/A.csproj", 6, widget, "1.0.0", legacy), Lock("t-sibling", "src/A/packages.lock.json", 5, widget, "1.0.0", "direct"),
                Ref("t-sibling", "src/B/B.csproj", 6, widget, "1.0.0", legacy));                                                               // A resolves the package; B's row has no resolution of its own
            Scan("t-target", Project("t-target", "src/Api/Api.csproj"), Framework("t-target", "src/Api/Api.csproj", "net10.0"),
                Ref("t-target", "src/Api/Api.csproj", 6, widget, "1.0.0", legacy), LockTf("t-target", "src/Api/packages.lock.json", "net8.0")); // the only resolution is for a framework the project does not target
            Scan("t-target-ok", Project("t-target-ok", "src/Api/Api.csproj"), Framework("t-target-ok", "src/Api/Api.csproj", "net10.0"),
                Ref("t-target-ok", "src/Api/Api.csproj", 6, widget, "1.0.0", legacy), LockTf("t-target-ok", "src/Api/packages.lock.json", "net10.0"));
            Scan("t-update", StatedRef("t-update", "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj"), Op("t-update", "src/App.csproj", 7, widget, "Update", "modification", "1.1.0", projectPath: "src/App.csproj"));
            Scan("t-orphan-op", Op("t-orphan-op", "src/App.csproj", 6, widget, "Update", "modification", "1.0.0"), Lock("t-orphan-op", "src/packages.lock.json", 5, widget, "1.0.0", "direct"));
            Scan("t-override-import", StatedRef("t-override-import", "Directory.Build.props", 3, widget, "", "src/App.csproj"),
                Op("t-override-import", "src/App.csproj", 6, widget, "Update", "modification", versionOverride: "9.9.9", projectPath: "src/App.csproj"), Pin("t-override-import", "Directory.Packages.props", 6, widget, "1.0.0"));
            Scan("t-override-one", StatedRef("t-override-one", "Directory.Build.props", 3, widget, "", "src/Api/Api.csproj"), StatedRef("t-override-one", "Directory.Build.props", 3, widget, "", "src/Worker/Worker.csproj"),
                Op("t-override-one", "src/Worker/Worker.csproj", 6, widget, "Update", "modification", versionOverride: "9.9.9", projectPath: "src/Worker/Worker.csproj"), Pin("t-override-one", "Directory.Packages.props", 6, widget, "1.0.0"));
            var tRepos = new[] { "t-plain", "t-patch", "t-future", "t-patch-guard", "t-old", "t-guard", "t-import", "t-sibling", "t-target", "t-target-ok", "t-update", "t-orphan-op", "t-override-import", "t-override-one" };
            var own1036 = Path.Combine(sidecars, "ownership-1036.json");
            File.WriteAllText(own1036, JsonSerializer.Serialize(new { schemaVersion = "ownership.v0", selfTeamId = "team-apps", ownerships = tRepos.Concat(new[] { "lib-producer" }).Select(r => new { repo = r, team = "team-apps" }) }));
            string IngestProduction(string name, params string[] repos)
            {
                var dir = Path.Combine(root, "fixtures-1036", name); Directory.CreateDirectory(dir);
                if (Ingest.Run(repos.Select(ScanDir).ToArray(), dir, Path.Combine(sidecars, "producer-evidence.v0.json"), own1036, Path.Combine(sidecars, "delta.json")) != 0) throw new Exception($"ingest exited non-zero ({name})");
                return dir;
            }
            { // one scope: the fixtures of this case never mix with the eligibility fixture's
                var all = IngestProduction("all", [.. tRepos, "lib-producer"]);
                var e = EvidenceOf(all);
                string EligibilityOf(string repo) => string.Join(",", e.Facts.Where(f => f.Repo == repo && f.PackageId == widget && f.ConstraintSource != "Directory.Packages.props").OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).Select(f => $"{f.ConstraintSource}={f.Eligibility}"));
                // ---- consumer eligibility: the scan's own word, or nothing ----
                Want("t-plain", EligibilityOf("t-plain"), "Project=declared");
                Want("t-patch", EligibilityOf("t-patch"), "Project=declared");
                Want("t-future", EligibilityOf("t-future"), "Project=unqualified");
                Want("t-patch-guard", EligibilityOf("t-patch-guard"), "Project=unqualified");
                if (e.Facts.Single(f => f.Repo == "t-patch").Operation != "Include") bad.Add("0.5.1 lost operation");
                if (CoverageOf(e, "t-future")?.Gaps.Any(g => g.Contains("project-file/0.5.2") && g.Contains("no qualified PackageReference Include")) != true)
                    bad.Add("unsupported extractor must be named without misreporting a missing operation");
                Want("t-old", EligibilityOf("t-old"), "Project=unqualified");
                Want("t-guard", EligibilityOf("t-guard"), "Project=unqualified");
                // the operation row is kept as evidence, states what it is, and is never a consumer
                var op = e.Facts.SingleOrDefault(f => f.Repo == "t-update" && f.Operation == "Update") ?? throw new Exception("the Update row disappeared from the evidence");
                if (e.Facts.Single(f => f.Repo == "t-update" && f.Operation == "Include").Eligibility != Eligibility.Declared) bad.Add("the stated Include must read declared and state its operation");
                if (op.Eligibility != Eligibility.Unqualified || op.Operation != "Update" || op.OperationReason != "modification" || op.DeclaredConstraint != "1.1.0" || op.Path != "src/App.csproj" || op.Line != 7)
                    bad.Add($"the operation row must state what it is ({op.Eligibility} {op.Operation} {op.OperationReason} {op.DeclaredConstraint} {op.Path}:{op.Line})");
                if (CoverageOf(e, "t-update")?.Gaps.Any(g => g.Contains("package operation(s)", StringComparison.Ordinal) && g.Contains("Update (modification)", StringComparison.Ordinal)) != true)
                    bad.Add($"the repository's coverage must name the operation it holds (got [{string.Join(" | ", CoverageOf(e, "t-update")?.Gaps ?? [])}])");
                // the owner is not the site: one row per owning project, each at the shared site; the pin names the projects it feeds
                var imported = e.Facts.Where(f => f.Repo == "t-import" && f.PackageId == widget).ToList();
                var owners = imported.Where(f => f.ConstraintSource == "Project").Select(f => string.Join(",", f.Projects)).OrderBy(x => x, StringComparer.Ordinal).ToList();
                if (imported.Count != 3 || imported.Any(f => f.Path != "Directory.Build.props" && f.ConstraintSource == "Project") || imported.Where(f => f.ConstraintSource == "Project").Any(f => f.Line != 3 || f.Eligibility != Eligibility.Declared)
                    || !owners.SequenceEqual(new[] { "src/Api/Api.csproj", "src/Worker/Worker.csproj" }))
                    bad.Add($"one declared row per owning project at the shared site (got {imported.Count} rows; owners {string.Join(" / ", owners)})");
                var pinRow = imported.SingleOrDefault(f => f.ConstraintSource == "Directory.Packages.props") ?? throw new Exception("the shared reference's pin is missing");
                if (pinRow.Eligibility != Eligibility.Derived || !pinRow.Projects.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "src/Api/Api.csproj", "src/Worker/Worker.csproj" }))
                    bad.Add($"the pin must name the projects whose references it feeds (got [{string.Join(",", pinRow.Projects)}] {pinRow.Eligibility})");
                // corroboration is per project and per target
                Want("t-sibling", EligibilityOf("t-sibling"), "Project=corroborated,Project=unqualified");
                Want("t-target", EligibilityOf("t-target"), "Project=unqualified");
                Want("t-target-ok", EligibilityOf("t-target-ok"), "Project=corroborated");
                // ---- the plan: what the scan states is a consumer with no lockfile behind it ----
                var plan = PlanOf(all);
                foreach (var repo in new[] { "t-plain", "t-patch", "t-import", "t-sibling", "t-target-ok", "t-update", "t-orphan-op", "t-override-import", "t-override-one" })
                    if (ClassOf(plan, repo) != "affected") bad.Add($"{repo} must be affected (got {ClassOf(plan, repo)})");
                foreach (var repo in new[] { "t-old", "t-future", "t-patch-guard", "t-guard", "t-target" })
                    if (ClassOf(plan, repo) == "not-affected") bad.Add($"{repo} holds a declaration the scan does not qualify: unknown, never clean not-affected");
                // ---- identity is ecosystem-specific: a change that names another ecosystem is refused by name ----
                var foreign = Path.Combine(root, "fixtures-1036", "python-delta");
                Directory.CreateDirectory(Path.Combine(foreign, "input"));
                foreach (var f in Directory.GetFiles(Path.Combine(all, "input"))) File.Copy(f, Path.Combine(foreign, "input", Path.GetFileName(f)), true);
                File.WriteAllText(Path.Combine(foreign, "input", "delta.json"), JsonSerializer.Serialize(new
                {
                    version = "package-delta.v1", sourceRepo = "https://example.invalid/example/lib-producer.git", sourceCommitSha = sha,
                    changes = new[] { new { id = "c1", packageName = widget, ecosystem = "python", changeType = "updated", oldVersion = "1.0.0", newVersion = "2.0.0" } },
                }));
                try { LoadEngine(foreign).BuildPlan(); bad.Add("a delta naming the python ecosystem planned NuGet evidence"); }
                catch (UaException ex) when (ex.Message.Contains("names ecosystem 'python'", StringComparison.Ordinal)) { }
                catch (Exception ex) { bad.Add($"the foreign-ecosystem delta must be rejected by name (got {ex.Message})"); }
                // ---- edit ownership: the site the resolution goes through ----
                List<(string Action, string Edits, string? Note)> UnitsOf(string repo, params (string Rel, string[] Lines)[] files) => UnitsFrom([ScanDir(repo), ScanDir("lib-producer")], own1036, repo, files);
                List<(string Action, string Edits, string? Note)> UnitsFrom(string[] scans, string ownership, string repo, params (string Rel, string[] Lines)[] files) // any scans of the repository: one, or two snapshots of it
                {
                    var perRepo = Path.Combine(root, "fixtures-1036", "apply-" + repo); Directory.CreateDirectory(perRepo);
                    if (Ingest.Run([.. scans, ScanDir("lib-producer")], perRepo, Path.Combine(sidecars, "producer-evidence.v0.json"), ownership, Path.Combine(sidecars, "delta.json")) != 0) throw new Exception($"ingest exited non-zero for {repo}");
                    var outDir = Path.Combine(root, "apply-1036", repo); Directory.CreateDirectory(outDir);
                    var rcApply = 0; var errorApply = "";
                    errorApply = StderrOf(() => rcApply = Apply.Run(perRepo, Checkout(repo, files), outDir));
                    if (rcApply != 0) throw new Exception($"apply exited {rcApply} for {repo}: {errorApply}");
                    var doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(outDir, "apply.v1.json")));
                    return doc.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == repo)
                        .Select(u => (u.GetProperty("action").GetString() ?? "",
                                      u.TryGetProperty("edits", out var ed) ? string.Join(" ; ", ed.EnumerateArray().Select(x => $"{x.GetProperty("path").GetString()}|{x.GetProperty("line").GetInt32()}|{x.GetProperty("oldVersion").GetString()}->{x.GetProperty("newVersion").GetString()}")) : "",
                                      u.TryGetProperty("note", out var n) ? n.GetString() : null)).ToList();
                }
                string EditsOf(string repo, params (string Rel, string[] Lines)[] files) => string.Join(" ; ", UnitsOf(repo, files).SelectMany(u => u.Edits.Length > 0 ? u.Edits.Split(" ; ") : Array.Empty<string>()));
                string FirstNote(string repo, params (string Rel, string[] Lines)[] files) => UnitsOf(repo, files).Select(u => u.Note).FirstOrDefault(n => n is not null) ?? "";
                var declared = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />");
                var declaredAndUpdated = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageReference Update=\"{widget}\" Version=\"1.1.0\" />");
                string[] sharedProps = ["<Project>", "  <ItemGroup>", $"    <PackageReference Include=\"{widget}\" />", "  </ItemGroup>", "</Project>", ""];
                string[] centralPins = ["<Project>", "  <PropertyGroup>", "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>", "  </PropertyGroup>", "  <ItemGroup>", $"    <PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />", "  </ItemGroup>", "</Project>", ""];
                Want("edit t-plain", EditsOf("t-plain", ("src/App.csproj", declared)), "src/App.csproj|6|1.0.0->2.0.0");
                Want("edit t-update", EditsOf("t-update", ("src/App.csproj", declaredAndUpdated)), "src/App.csproj|7|1.1.0->2.0.0");
                if (!FirstNote("t-update", ("src/App.csproj", declaredAndUpdated)).Contains("not edited: src/App.csproj:6 1.0.0 — src/App.csproj resolves Example.Widget through src/App.csproj:7, not here", StringComparison.Ordinal))
                    bad.Add($"the superseded Include must be kept and named (note [{FirstNote("t-update", ("src/App.csproj", declaredAndUpdated))}])");
                // the Update is audit-only as a row and the version's site as an edit: the note says both
                if (!FirstNote("t-update", ("src/App.csproj", declaredAndUpdated)).Contains("audit only, never consumer evidence: src/App.csproj:7 Update (modification; version site for src/App.csproj)", StringComparison.Ordinal))
                    bad.Add($"the stated Update must be named as audit-only and as the version site (note [{FirstNote("t-update", ("src/App.csproj", declaredAndUpdated))}])");
                Want("edit t-orphan-op", EditsOf("t-orphan-op", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />"))), "");
                Want("edit t-import", EditsOf("t-import", ("src/Api/Api.csproj", Csproj()), ("src/Worker/Worker.csproj", Csproj()), ("Directory.Build.props", sharedProps), ("Directory.Packages.props", centralPins)), "Directory.Packages.props|6|1.0.0->2.0.0");
                Want("edit t-override-import", EditsOf("t-override-import", ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" VersionOverride=\"9.9.9\" />")), ("Directory.Build.props", sharedProps), ("Directory.Packages.props", centralPins)), "");
                Want("edit t-override-one", EditsOf("t-override-one", ("src/Api/Api.csproj", Csproj()), ("src/Worker/Worker.csproj", Csproj($"<PackageReference Update=\"{widget}\" VersionOverride=\"9.9.9\" />")), ("Directory.Build.props", sharedProps), ("Directory.Packages.props", centralPins)), "Directory.Packages.props|6|1.0.0->2.0.0");
                // ---- one repository, two snapshots read together: a historical scan that cannot name the operation and a new one that can.
                // The site is ONE row, and it is the row that states more — whichever directory was read first. A row the newer scan
                // supersedes leaves no diagnostic behind. ----
                string Snapshot(string name, string repo, params string[] rows) // Scan's manifest shape, in a directory of its own, under its own scan id
                {
                    Scan(repo, rows);
                    var dir = Path.Combine(root, "fixtures-1036", "snapshots", name); Directory.CreateDirectory(dir);
                    foreach (var file in Directory.GetFiles(ScanDir(repo))) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
                    var manifest = Path.Combine(dir, "scan-manifest.json");
                    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace($"\"scanId\":\"scan-{repo}\"", $"\"scanId\":\"scan-{name}\"", StringComparison.Ordinal));
                    return dir;
                }
                const string twice = "t-twice", twiceOp = "t-twice-op";
                var historical = Snapshot("twice-historical", twice, Ref(twice, "src/App.csproj", 6, widget, "1.0.0", legacy));                        // under the pinned extractor: a row that cannot say Include from Update
                var current = Snapshot("twice-current", twice, StatedRef(twice, "src/App.csproj", 6, widget, "1.0.0", "src/App.csproj"));
                // the historical scan corroborated this site through a resolved direct dependency; the new scan states that it is an Update
                var historicalOp = Snapshot("twice-op-historical", twiceOp, Ref(twiceOp, "src/App.csproj", 6, widget, "1.0.0", legacy), Lock(twiceOp, "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
                    Project(twiceOp, "src/App.csproj"), Framework(twiceOp, "src/App.csproj", "net8.0"));
                var currentOp = Snapshot("twice-op-current", twiceOp, Op(twiceOp, "src/App.csproj", 6, widget, "Update", "modification", "1.0.0", projectPath: "src/App.csproj"), Lock(twiceOp, "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
                    Project(twiceOp, "src/App.csproj"), Framework(twiceOp, "src/App.csproj", "net8.0"));
                var ownTwice = Path.Combine(sidecars, "ownership-1036-twice.json");
                File.WriteAllText(ownTwice, JsonSerializer.Serialize(new { schemaVersion = "ownership.v0", selfTeamId = "team-apps", ownerships = new[] { twice, twiceOp, "lib-producer" }.Select(r => new { repo = r, team = "team-apps" }) }));
                var read = 0;
                foreach (var historicalFirst in new[] { true, false })
                {
                    var readLabel = $"two snapshots, historical read {(historicalFirst ? "first" : "second")}";
                    var includeScans = historicalFirst ? new[] { historical, current } : [current, historical];
                    var updateScans = historicalFirst ? new[] { historicalOp, currentOp } : [currentOp, historicalOp];
                    var dir = Path.Combine(root, "fixtures-1036", $"twice-{++read}"); Directory.CreateDirectory(dir);
                    if (Ingest.Run([.. includeScans, .. updateScans, ScanDir("lib-producer")], dir, Path.Combine(sidecars, "producer-evidence.v0.json"), ownTwice, Path.Combine(sidecars, "delta.json")) != 0) throw new Exception($"ingest exited non-zero ({readLabel})");
                    var e2 = EvidenceOf(dir);
                    // on disk every source row; what a reader sees is the row that states more at the site
                string RowsIn(string repo, IEnumerable<Fact> rows) => string.Join(",", rows.Where(f => f.Repo == repo && f.PackageId == widget && f.ConstraintSource != "Directory.Packages.props").OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Operation ?? "", StringComparer.Ordinal).Select(f => $"{f.ConstraintSource}={f.Eligibility}/{f.Operation ?? "-"}"));
                string RowsOf(string repo) => RowsIn(repo, e2.Facts);
                string SeenOf(string repo) => RowsIn(repo, (LoadEngine(dir).FactsView.GetValueOrDefault(repo) ?? []).Concat(LoadEngine(dir).UnqualifiedView.GetValueOrDefault(repo) ?? [])); // what a reader sees: one row per site
                    Want($"{readLabel}: the Include, on disk", RowsOf(twice), "Project=corroborated/-,Project=declared/Include"); // the older scan's row is corroborated by the declaration beside it and stays a source row
                    Want($"{readLabel}: the Include, as read", SeenOf(twice), "Project=declared/Include");
                    Want($"{readLabel}: the Update, on disk", RowsOf(twiceOp), "Project=corroborated/-,Project=unqualified/Update");
                    Want($"{readLabel}: the Update, as read", SeenOf(twiceOp), "Project=unqualified/Update");
                    var plan2 = PlanOf(dir);
                    Want($"{readLabel}: the stated Include is a consumer", ClassOf(plan2, twice), "affected");
                    Want($"{readLabel}: the Update's repository is a consumer on its lockfile", ClassOf(plan2, twiceOp), "affected");
                    foreach (var repo in new[] { twice, twiceOp })
                    {
                        var gaps = CoverageOf(e2, repo)?.Gaps ?? [];
                        if (gaps.Any(g => g.Contains("cannot establish consumption", StringComparison.Ordinal)) || (repo == twiceOp) != gaps.Any(g => g.Contains("Update (modification)", StringComparison.Ordinal)))
                            bad.Add($"{readLabel}: the coverage of {repo} must describe the surviving row alone (got [{string.Join(" | ", gaps)}])");
                    }
                    // the edit follows the surviving row
                    Want($"{readLabel}: edit {twice}", string.Join(" ; ", UnitsFrom(includeScans, ownTwice, twice, ("src/App.csproj", declared)).SelectMany(u => u.Edits.Length > 0 ? u.Edits.Split(" ; ") : Array.Empty<string>())), "src/App.csproj|6|1.0.0->2.0.0");
                    var updateUnits = UnitsFrom(updateScans, ownTwice, twiceOp, ("src/App.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
                    if (updateUnits.Any(u => u.Edits.Length > 0) || !updateUnits.Any(u => u.Note?.Contains("audit only, never consumer evidence: src/App.csproj:6 Update (modification)", StringComparison.Ordinal) == true))
                        bad.Add($"{readLabel}: the Update is never edited and is named as audit-only (got [{string.Join(" | ", updateUnits.Select(u => $"{u.Action}: {u.Edits} {u.Note}"))}])");
                }
            }
            if (bad.Count > 0) throw new Exception($"{bad.Count} contract-1036 check(s) wrong: " + string.Join("; ", bad));
        });


        // ---- the checkout is bound before anything in it is read (contract §24) ----
        // What follows goes through the real apply entry point. The reader itself — what it refuses, what it
        // costs, what it hands back — is driven with counting fakes in CheckoutBoundarySelfTest.
        (int Rc, string Err) Captured(Func<int> run)
        {
            var prior = Console.Error; var sw = new StringWriter();
            Console.SetError(sw);
            try { return (run(), sw.ToString()); }
            finally { Console.SetError(prior); }
        }
        string ApplyText(string outDir) => File.ReadAllText(Path.Combine(outDir, "apply.v1.json"));
        string EditsIn(string outDir) => string.Join(" ; ", JsonSerializer.Deserialize<JsonElement>(ApplyText(outDir)).GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray())
            .SelectMany(u => u.TryGetProperty("edits", out var ed) ? ed.EnumerateArray() : (IEnumerable<JsonElement>)Array.Empty<JsonElement>())
            .Select(x => $"{x.GetProperty("path").GetString()}|{x.GetProperty("line").GetInt32()}|{x.GetProperty("oldVersion").GetString()}->{x.GetProperty("newVersion").GetString()}"));
        // a repository whose consumer evidence is a lock file beside a site the scan cannot name the operation of
        void BindScan(string repo, string at) => Scan(repo, Ref(repo, at, 6, widget, "1.0.0", capable, declaration: "include")); // a declaration the scan states: a consumer with no lock file behind it
        BindScan("b-snap", "src/App.csproj");
        BindScan("b-out", "../outside.csproj");
        BindScan("b-own", "src/App.csproj");
        BindScan("b-other", "src/Other.csproj");
        var ownBind = Path.Combine(sidecars, "ownership-bind.json");
        File.WriteAllText(ownBind, JsonSerializer.Serialize(new { schemaVersion = "ownership.v0", selfTeamId = "team-apps", ownerships = new[] { "b-snap", "b-out", "b-own", "b-other", "b-git", "b-gitx", "u-orphan", "u-include", "u-many", "u-lockonly", "p-include", "p-orphan", "p-drift",
                "sample-near", "sample-off", "sample-chain", "sample-child", "sample-dual", "w-imports", "w-import", "w-thisdir", "w-override", "w-override-cpm", "w-override-order", "w-assetfilter", "w-guardsonly", "w-opmismatch", "w-valueline", "w-valueline-kept", "w-nested", "w-cond", "w-removed", "w-target", "w-dbt", "w-dbp", "w-shared", "w-pindup", "w-cpmversion", "w-pincase", "w-sdk", "w-fancy", "w-choose", "w-link", "w-list", "lib-producer" }.Select(r => new { repo = r, team = "team-apps" }) }));
        string BindFixture(string name, params string[] repos)
        {
            var dir = Path.Combine(root, "fixtures-bind", name); Directory.CreateDirectory(dir);
            var prior = Ingest.ExplicitDeclaration;
            Ingest.ExplicitDeclaration = (extractor, props) => extractor == capable && props is not null && props.TryGetValue("syntheticDeclaration", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            try { if (Ingest.Run([.. repos.Select(ScanDir), ScanDir("lib-producer")], dir, Path.Combine(sidecars, "producer-evidence.v0.json"), ownBind, Path.Combine(sidecars, "delta.json")) != 0) throw new Exception($"ingest exited non-zero ({name})"); }
            finally { Ingest.ExplicitDeclaration = prior; }
            return dir;
        }
        var declaredLines = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />");

        Case("checkout-binding-unbound (a checkout that is neither a git repository at the evidence's revision nor a tree with a snapshot descriptor yields no edit: apply refuses by name, lists every candidate site as advisory, and writes nothing)", () =>
        {
            var bad = new List<string>();
            var fixture = BindFixture("b-snap", "b-snap");
            var dir = Checkout("b-snap", ("src/App.csproj", declaredLines));
            File.Delete(Path.Combine(dir, CheckoutBinding.SnapshotFileName));
            var projectFile = Path.Combine(dir, "src", "App.csproj");
            var beforeApply = File.ReadAllBytes(projectFile);
            var outDir = Path.Combine(root, "apply-bind", "unbound");
            var (rc, err) = Captured(() => Apply.Run(fixture, dir, outDir));
            if (rc != Apply.RefusalExit) bad.Add($"an unbound checkout must refuse (6), got {rc}");
            foreach (var text in new[] { "checkout not verified — the checkout is neither a git repository at a commit nor a tree with a verified snapshot descriptor; no edit is derived", "b-snap: advisory — no verified checkout for b-snap, no edit is derived (the checkout is neither", "candidate sites: src/App.csproj:6 1.0.0" })
                if (!err.Contains(text, StringComparison.Ordinal)) bad.Add($"the refusal must say [{text}] (got [{err.Trim()}])");
            if (Directory.Exists(outDir)) bad.Add("a refusal wrote an output directory");
            if (!File.ReadAllBytes(projectFile).SequenceEqual(beforeApply)) bad.Add("the checkout was touched");
            if (bad.Count > 0) throw new Exception($"{bad.Count} checkout-binding check(s) wrong: " + string.Join("; ", bad));
        });

        Case("checkout-binding-unverified-site (a site the verified checkout does not hold, or holds differently from its revision, is never an edit: apply refuses by name and writes nothing)", () =>
        {
            var bad = new List<string>();
            var fixture = BindFixture("b-snap", "b-snap");
            void RefusedBy(string what, string dir, string outDir, string reason)
            {
                var (rc, err) = Captured(() => Apply.Run(fixture, dir, outDir));
                if (rc != Apply.RefusalExit) bad.Add($"[{what}] must refuse (6), got {rc}");
                if (!err.Contains("stale evidence: src/App.csproj:6 1.0.0 — " + reason + " — refused", StringComparison.Ordinal)) bad.Add($"[{what}] the refusal must name the site and [{reason}] (got [{err.Trim()}])");
                if (Directory.Exists(outDir)) bad.Add($"[{what}] a refusal wrote an output directory");
            }
            RefusedBy("a site the checkout does not hold", Checkout("b-snap"), Path.Combine(root, "apply-bind", "missing"), "the file does not exist in the checkout at the evidence revision");
            // a file that is there but not as the evidence's revision has it
            var changed = Checkout("b-snap", ("src/App.csproj", declaredLines));
            File.WriteAllText(Path.Combine(changed, "src", "App.csproj"), string.Join("\n", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", "<!-- changed after the snapshot -->")));
            RefusedBy("a site that differs from the verified revision", changed, Path.Combine(root, "apply-bind", "changed"), "not read — differs from the verified snapshot");
            if (bad.Count > 0) throw new Exception($"{bad.Count} checkout-binding check(s) wrong: " + string.Join("; ", bad));
        });

        Case("checkout-binding-outside-site (a site path that leaves the checkout is refused unread, whatever the file beside the checkout says; none of it reaches any output)", () =>
        {
            var bad = new List<string>();
            var fixture = BindFixture("b-out", "b-out");
            var beside = Path.Combine(root, "checkouts", "outside.csproj"); // ../outside.csproj from inside the checkout
            var run = 0;
            foreach (var outsideLine in new[] { $"    <PackageReference Include=\"{widget}\" Version=\"1.0.0\" />", $"    <PackageReference Update=\"{widget}\" Version=\"1.0.0\" />" })
            {
                File.WriteAllText(beside, string.Join("\n", Csproj(outsideLine)));
                var outDir = Path.Combine(root, "apply-bind", "outside-" + ++run);
                var (rc, err) = Captured(() => Apply.Run(fixture, Checkout("b-out"), outDir));
                var what = outsideLine.Contains("Include=", StringComparison.Ordinal) ? "an Include beside the checkout" : "an Update beside the checkout";
                if (rc != Apply.RefusalExit) bad.Add($"[{what}] must refuse (6), got {rc}");
                // the same refusal whatever the file beside the checkout says: none of it was read
                if (!err.Contains("stale evidence: ../outside.csproj:6 1.0.0 — not read — the path is not a normalized repository-relative path — refused", StringComparison.Ordinal)) bad.Add($"[{what}] the refusal must say the path was not read (got [{err.Trim()}])");
                if (Directory.Exists(outDir)) bad.Add($"[{what}] a refusal wrote an output directory");
                if (File.ReadAllText(beside) != string.Join("\n", Csproj(outsideLine))) bad.Add($"[{what}] the file beside the checkout was touched");
            }
            if (bad.Count > 0) throw new Exception($"{bad.Count} checkout-binding check(s) wrong: " + string.Join("; ", bad));
        });

        Case("checkout-binding-one-repository (a bound checkout is read for its own repository alone: another repository's site is never looked up in it, and is advisory — this run verified no checkout for it)", () =>
        {
            var bad = new List<string>();
            var fixture = BindFixture("b-own+b-other", "b-own", "b-other");
            // b-other's site as b-own's checkout happens to hold it: an Update, which would refuse the site were it read
            var dir = Checkout("b-own", ("src/App.csproj", declaredLines), ("src/Other.csproj", Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
            var outDir = Path.Combine(root, "apply-bind", "two-repos");
            var (rc, err) = Captured(() => Apply.Run(fixture, dir, outDir));
            if (rc != 0) bad.Add($"one verified checkout must edit for its own repository (got {rc}: {err.Trim()})");
            else if (EditsIn(outDir) != "src/App.csproj|6|1.0.0->2.0.0") bad.Add($"only b-own's site may be an edit (got [{EditsIn(outDir)}])");
            if (err.Contains("src/Other.csproj:6", StringComparison.Ordinal)) bad.Add($"the other repository's site was read through this checkout (got [{err.Trim()}])");
            var other = JsonDocument.Parse(ApplyText(outDir)).RootElement.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == "b-other").ToList();
            var note = other.Count == 1 && other[0].TryGetProperty("note", out var n) ? n.GetString() ?? "" : "";
            if (other.Count != 1 || other[0].GetProperty("action").GetString() != "no-edit-site" || other[0].GetProperty("edits").GetArrayLength() != 0
                || !note.Contains("advisory — no verified checkout for b-other", StringComparison.Ordinal) || !note.Contains("this run verified the checkout of b-own, not of b-other", StringComparison.Ordinal) || !note.Contains("src/Other.csproj:6 1.0.0", StringComparison.Ordinal))
                bad.Add($"the other repository's unit must be advisory, saying which checkout was verified and naming its candidate site (got {string.Join(" | ", other.Select(u => u.ToString()))})");
            if (bad.Count > 0) throw new Exception($"{bad.Count} checkout-binding check(s) wrong: " + string.Join("; ", bad));
        });

        Case("checkout-binding-git (a real clone binds by its origin and HEAD: clean at the evidence's revision it edits; a moved HEAD, a relevant local change, an ignored file an edit is decided from, or an origin naming another repository each refuse by name and write nothing)", () =>
        {
            var bad = new List<string>();
            if (OperatingSystem.IsWindows()) { Console.WriteLine("note: checkout-binding-git runs where the suite's shells are POSIX; skipped on Windows"); return; }
            string Git(string dir, params string[] args)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", dir }.Concat(args)) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = System.Diagnostics.Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception($"git {string.Join(' ', args)} exited {p.ExitCode}: {e.Trim()}");
                return o;
            }
            string Clone(string name)
            {
                var gitRoot = Path.Combine(root, "git", name); Directory.CreateDirectory(gitRoot);
                var bare = Path.Combine(gitRoot, name + ".git"); Git(gitRoot, "init", "-q", "--bare", bare);
                var clone = Path.Combine(gitRoot, name); Git(gitRoot, "clone", "-q", bare, clone);
                return clone;
            }
            string[] identity = ["-c", "user.name=ua-selftest", "-c", "user.email=ua@example.invalid"];
            void Put(string clone, string rel, string[] lines) { var full = Path.Combine(clone, rel); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllLines(full, lines); }
            void Drop(string path) { if (File.Exists(path)) File.Delete(path); }
            string TakeRevision(string repo) // the scans of a repository state the commit its clone is at
            {
                var head = Git(Path.Combine(root, "git", repo, repo), "rev-parse", "HEAD").Trim();
                foreach (var f in new[] { "facts.ndjson", "scan-manifest.json" }) File.WriteAllText(Path.Combine(ScanDir(repo), f), File.ReadAllText(Path.Combine(ScanDir(repo), f)).Replace(placeholder, head, StringComparison.Ordinal));
                return head;
            }
            void RefusedBy(string what, string fixture, string clone, string outDir, string reason)
            {
                var (rc, err) = Captured(() => Apply.Run(fixture, clone, outDir));
                if (rc != Apply.RefusalExit) bad.Add($"[{what}] must refuse (6), got {rc}");
                if (!err.Contains(reason, StringComparison.Ordinal)) bad.Add($"[{what}] the refusal must say [{reason}] (got [{err.Trim()}])");
                if (Directory.Exists(outDir)) bad.Add($"[{what}] a refusal wrote an output directory");
            }

            // ---- a clone at the evidence's revision ----
            var clone = Clone("b-git");
            Put(clone, "src/App.csproj", declaredLines); Put(clone, "README.md", ["# b-git"]);
            Git(clone, [.. identity, "add", "-A"]); Git(clone, [.. identity, "commit", "-q", "-m", "init"]);
            BindScan("b-git", "src/App.csproj"); TakeRevision("b-git");
            var fixture = BindFixture("b-git", "b-git");
            var outDir = Path.Combine(root, "apply-bind", "git");
            if (Apply.Run(fixture, clone, outDir) != 0) bad.Add("a clean clone at the evidence's revision must edit (see the lines above)");
            else if (!string.Equals(EditsIn(outDir), "src/App.csproj|6|1.0.0->2.0.0", StringComparison.Ordinal)) bad.Add($"the control run did not edit src/App.csproj:6 alone (got [{EditsIn(outDir)}])");
            // a local change that is no file an edit is decided from does not block
            Put(clone, "README.md", ["# b-git", "a local note"]);
            var outNoise = Path.Combine(root, "apply-bind", "git-noise");
            if (Apply.Run(fixture, clone, outNoise) != 0) bad.Add("a local change to a file no edit is decided from must not block binding");
            Git(clone, "checkout", "--", "README.md");
            // a relevant local change, staged or not
            File.AppendAllText(Path.Combine(clone, "src", "App.csproj"), "<!-- local -->\n");
            RefusedBy("a modified project file", fixture, clone, Path.Combine(root, "apply-bind", "git-drift"), "the working tree differs from HEAD where an edit is decided (src/App.csproj)");
            Git(clone, [.. identity, "add", "src/App.csproj"]);
            RefusedBy("a staged project file", fixture, clone, Path.Combine(root, "apply-bind", "git-staged"), "the working tree differs from HEAD where an edit is decided (src/App.csproj)");
            Git(clone, "reset", "-q", "--hard", "HEAD");
            // a relevant file HEAD does not know: untracked, or ignored by a rule of its own
            Put(clone, "Directory.Build.props", ["<Project />"]);
            RefusedBy("an untracked props file", fixture, clone, Path.Combine(root, "apply-bind", "git-untracked"), "the working tree differs from HEAD where an edit is decided (Directory.Build.props)");
            Drop(Path.Combine(clone, "Directory.Build.props"));
            var exclude = Path.Combine(clone, ".git", "info", "exclude");
            File.AppendAllText(exclude, "src/Generated.props\n");
            Put(clone, "src/Generated.props", ["<Project />"]);
            RefusedBy("an ignored props file", fixture, clone, Path.Combine(root, "apply-bind", "git-ignored"), "the working tree differs from HEAD where an edit is decided (src/Generated.props)");
            Drop(Path.Combine(clone, "src", "Generated.props"));
            File.WriteAllText(exclude, File.ReadAllText(exclude).Replace("src/Generated.props\n", "", StringComparison.Ordinal));
            // the revision moved, or the origin names another repository, or there is none
            Git(clone, [.. identity, "commit", "-q", "--allow-empty", "-m", "moved"]);
            var head = Git(clone, "rev-parse", "HEAD").Trim();
            RefusedBy("a moved HEAD", fixture, clone, Path.Combine(root, "apply-bind", "git-moved"), $"the checkout is at {head[..12]}; the evidence was taken at");
            Git(clone, "reset", "-q", "--hard", "HEAD~1");
            Git(clone, "remote", "set-url", "origin", Path.Combine(root, "git", "other.git"));
            RefusedBy("another repository's origin", fixture, clone, Path.Combine(root, "apply-bind", "git-other"), "no repository in the evidence is the one");
            Git(clone, "remote", "remove", "origin");
            RefusedBy("no origin", fixture, clone, Path.Combine(root, "apply-bind", "git-noorigin"), "the repository has no origin remote: its identity cannot be checked against the evidence");

            // ---- a file the scanner saw in the working tree that HEAD does not hold, inside a directory ignored as a whole ----
            var cloneX = Clone("b-gitx");
            Put(cloneX, "README.md", ["# b-gitx"]);
            Git(cloneX, [.. identity, "add", "-A"]); Git(cloneX, [.. identity, "commit", "-q", "-m", "init"]);
            BindScan("b-gitx", "ignored-dir/x.csproj"); TakeRevision("b-gitx");
            File.AppendAllText(Path.Combine(cloneX, ".git", "info", "exclude"), "ignored-dir/\n");
            Put(cloneX, "ignored-dir/x.csproj", declaredLines);
            var fixtureX = BindFixture("b-gitx", "b-gitx");
            var outX = Path.Combine(root, "apply-bind", "git-ignored-site");
            RefusedBy("a site HEAD does not hold", fixtureX, cloneX, outX, "stale evidence: ignored-dir/x.csproj:6 1.0.0 — not read — is not part of the revision the evidence was taken at — refused");
            if (bad.Count > 0) throw new Exception($"{bad.Count} checkout-binding check(s) wrong: " + string.Join("; ", bad));
        });

        // ---- item 4: an ecosystem is decided before a row is indexed; a row is qualified only by evidence of its own
        // revision, project and target; rows from different sources are kept apart ----
        string With(string row, string key, string value) { var n = System.Text.Json.Nodes.JsonNode.Parse(row)!; n["properties"]![key] = value; return n.ToJsonString(); }
        string Without(string row, params string[] keys) { var n = System.Text.Json.Nodes.JsonNode.Parse(row)!; foreach (var key in keys) n["properties"]!.AsObject().Remove(key); return n.ToJsonString(); }
        string At(string row, string commit) { var n = System.Text.Json.Nodes.JsonNode.Parse(row)!; n["commitSha"] = commit; return n.ToJsonString(); }
        string Foreign(string row, string ecosystem) => With(With(row, "ecosystem", ecosystem), "packageManager", ecosystem);
        const string sha2 = "0000000000000000000000000000000000000002";
        const string site = "src/App.csproj";
        string ShapeOf(PackageEvidence e, string repo) => string.Join(",", e.Facts.Where(f => f.Repo == repo && f.PackageId.Equals(widget, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Tfm, StringComparer.Ordinal)
            .Select(f => $"{f.ConstraintSource}={f.Eligibility}/{f.Operation ?? "-"}/{(string.IsNullOrEmpty(f.CommitSha) ? "norev" : f.CommitSha[^1])}/{f.Tfm ?? ""}"));
        List<string> LockRowsOf(string fx) => File.Exists(Path.Combine(fx, "input", "lockfile-rows.v2.json"))
            ? JsonDocument.Parse(File.ReadAllText(Path.Combine(fx, "input", "lockfile-rows.v2.json"))).RootElement.GetProperty("repos").EnumerateArray()
                .SelectMany(r => r.GetProperty("rows").EnumerateArray().Select(x => $"{r.GetProperty("repo").GetString()}|{x.GetProperty("packageId").GetString()}|{x.GetProperty("lockfile").GetString()}|{x.GetProperty("tfm").GetString()}")).ToList()
            : [];

        Case("ingest-ecosystem (a row of another ecosystem is decided before it is indexed: it qualifies no NuGet row, reaches no lock rows and no pin, and owns no lock file; a row that names no NuGet kind is not read)", () =>
        {
            var bad = new List<string>();
            void Want(string what, string got, string want) { if (got != want) bad.Add($"{what}: [{got}] (want [{want}])"); }
            Scan("x-foreign-lock", Ref("x-foreign-lock", site, 6, widget, "1.0.0", legacy), Foreign(Lock("x-foreign-lock", "poetry.lock", 5, widget, "1.0.0", "direct"), "python"));
            Scan("x-foreign-declared", Ref("x-foreign-declared", site, 6, widget, "1.0.0", legacy), Foreign(Ref("x-foreign-declared", site, 7, widget, "1.0.0", capable, declaration: "include"), "python"));
            Scan("x-foreign-pin", Ref("x-foreign-pin", site, 6, widget, "", legacy), Foreign(Pin("x-foreign-pin", "Directory.Packages.props", 3, widget, "1.0.0"), "python"));
            Scan("x-foreign-owner", Ref("x-foreign-owner", site, 6, widget, "1.0.0", legacy), Lock("x-foreign-owner", "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
                ProjectAt("x-foreign-owner", site, "python")); // the only project the scan declares where the lock file sits is not a NuGet one
            Scan("x-no-kind", Without(With(Ref("x-no-kind", site, 6, widget, "1.0.0", legacy), "manifestKind", "pyproject.toml"), "ecosystem", "packageManager", "sourceKind", "surfaceKind"));
            Scan("x-nuget-kind", Without(Ref("x-nuget-kind", site, 6, widget, "1.0.0", legacy), "ecosystem", "packageManager"));
            Scan("x-mixed-ok", Ref("x-mixed-ok", "src/Other.csproj", 6, widget, "1.0.0", legacy), Lock("x-mixed-ok", "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
                ProjectAt("x-mixed-ok", "src/pyproject.toml", "python"), ProjectAt("x-mixed-ok", "src/Other.csproj"), Targets("x-mixed-ok", "src/Other.csproj", "net8.0"));
            var fx = Path.Combine(root, "fixtures-x", "ecosystem"); Directory.CreateDirectory(fx);
            if (IngestInto(fx, "x-foreign-lock", "x-foreign-declared", "x-foreign-pin", "x-foreign-owner", "x-no-kind", "x-nuget-kind", "x-mixed-ok") != 0) throw new Exception("ingest exited non-zero");
            var e = EvidenceOf(fx);
            Want("a python lock row beside a NuGet row", ShapeOf(e, "x-foreign-lock"), "Project=unqualified/-/1/");
            Want("a python declaration beside a NuGet row", ShapeOf(e, "x-foreign-declared"), "Project=unqualified/-/1/");
            Want("a python pin beside a NuGet row", ShapeOf(e, "x-foreign-pin"), "Project=unqualified/-/1/");
            Want("a python project where the lock file sits", ShapeOf(e, "x-foreign-owner"), "Project=unqualified/-/1/");
            Want("a row that names no NuGet kind", e.Facts.Count(f => f.Repo == "x-no-kind").ToString(), "0");
            Want("a NuGet row that states no ecosystem", ShapeOf(e, "x-nuget-kind"), "Project=unqualified/-/1/");
            Want("control: the one NuGet project beside the lock file", ShapeOf(e, "x-mixed-ok"), "Project=corroborated/-/1/");
            var lockRows = LockRowsOf(fx);
            if (lockRows.Any(l => l.Contains("poetry.lock", StringComparison.Ordinal))) bad.Add($"a row of another ecosystem reached the lock rows: {string.Join(" ; ", lockRows)}");
            if (lockRows.Count != 2 || lockRows.Count(l => l.StartsWith("x-foreign-owner|", StringComparison.Ordinal)) != 1 || lockRows.Count(l => l.StartsWith("x-mixed-ok|", StringComparison.Ordinal)) != 1)
                bad.Add($"the NuGet lock rows and only those (got {string.Join(" ; ", lockRows)})");
            foreach (var repo in new[] { "x-foreign-lock", "x-foreign-declared", "x-foreign-pin", "x-foreign-owner" })
            {
                var gaps = CoverageOf(e, repo)?.Gaps ?? [];
                if (!gaps.Any(g => g.Contains("ecosystem 'python'", StringComparison.Ordinal) || g.Contains("another ecosystem", StringComparison.Ordinal)))
                    bad.Add($"{repo}: the coverage must say that rows of another ecosystem were not read (got [{string.Join(" | ", gaps)}])");
            }
            if (bad.Count > 0) throw new Exception($"{bad.Count} ecosystem check(s) wrong: " + string.Join("; ", bad));
        });

        Case("ingest-corroboration (a resolved direct row qualifies a reference row only at a known, equal revision, for a project it unambiguously belongs to, at a target that project declares — the same for a declared reference and for a central pin)", () =>
        {
            var bad = new List<string>();
            void Want(string what, string got, string want) { if (got != want) bad.Add($"{what}: [{got}] (want [{want}])"); }
            string Site(string repo) => Ref(repo, site, 6, widget, "1.0.0", legacy);
            string RefAt(string repo, string tfm) => With(Site(repo), "targetFramework", tfm);
            string Beside(string repo) => Lock(repo, "src/packages.lock.json", 5, widget, "1.0.0", "direct");
            string LockTfm(string repo, string tfm) => With(Beside(repo), "targetFramework", tfm);
            string Deps(string repo) => Without(With(With(With(Lock(repo, "deps.json", 1, widget, "1.0.0", "direct"), "manifestKind", "deps.json"), "manifestPath", "src/App/bin/Debug/net8.0/deps.json"), "targetFramework", "net8.0"), "lockfilePath", "lockfileHash");
            Scan("x-lock-norev", Site("x-lock-norev"), At(Beside("x-lock-norev"), "unknown"), ProjectAt("x-lock-norev", site), Targets("x-lock-norev", site, "net8.0"));
            Scan("x-lock-rev2", Site("x-lock-rev2"), At(Beside("x-lock-rev2"), sha2), ProjectAt("x-lock-rev2", site), Targets("x-lock-rev2", site, "net8.0"));
            Scan("x-ref-norev", At(Site("x-ref-norev"), "unknown"), Beside("x-ref-norev"), ProjectAt("x-ref-norev", site), Targets("x-ref-norev", site, "net8.0"));
            Scan("x-ref-rev2", At(Site("x-ref-rev2"), sha2), Beside("x-ref-rev2"), ProjectAt("x-ref-rev2", site), Targets("x-ref-rev2", site, "net8.0"));
            Scan("x-owner-none", Site("x-owner-none"), Lock("x-owner-none", "packages.lock.json", 5, widget, "1.0.0", "direct"), ProjectAt("x-owner-none", site), Targets("x-owner-none", site, "net8.0"));
            Scan("x-owner-two", Site("x-owner-two"), Beside("x-owner-two"), ProjectAt("x-owner-two", site), ProjectAt("x-owner-two", "src/Other.csproj"), Targets("x-owner-two", site, "net8.0"));
            Scan("x-owner-parent", Ref("x-owner-parent", "src/App/App.csproj", 6, widget, "1.0.0", legacy), Lock("x-owner-parent", "src/packages.lock.json", 5, widget, "1.0.0", "direct"),
                ProjectAt("x-owner-parent", "src/App/App.csproj"), Targets("x-owner-parent", "src/App/App.csproj", "net8.0"));
            Scan("x-target-none", Site("x-target-none"), Without(Beside("x-target-none"), "targetFramework"), ProjectAt("x-target-none", site), Targets("x-target-none", site, "net8.0"));
            Scan("x-target-unknown", Site("x-target-unknown"), Beside("x-target-unknown"), ProjectAt("x-target-unknown", site));
            Scan("x-target-other", Site("x-target-other"), LockTfm("x-target-other", "net10.0"), ProjectAt("x-target-other", site), Targets("x-target-other", site, "net8.0"));
            Scan("x-row-target", RefAt("x-row-target", "net8.0"), LockTfm("x-row-target", "net10.0"), ProjectAt("x-row-target", site), Targets("x-row-target", site, "net8.0", "net10.0"));
            Scan("x-row-target-ok", RefAt("x-row-target-ok", "net10.0"), LockTfm("x-row-target-ok", "net10.0"), ProjectAt("x-row-target-ok", site), Targets("x-row-target-ok", site, "net8.0", "net10.0"));
            Scan("x-ok", Site("x-ok"), Beside("x-ok"), ProjectAt("x-ok", site), Targets("x-ok", site, "net8.0"));
            Scan("x-ok-multi", Site("x-ok-multi"), LockTfm("x-ok-multi", "net10.0"), ProjectAt("x-ok-multi", site), Targets("x-ok-multi", site, "net8.0", "net10.0"));
            var buildCases = new[] { "x-ok-deps", "x-missing-meta", "x-mtime", "x-stale-row", "x-wrong-build", "x-no-hash",
                "x-empty-state", "x-row-sha", "x-invalid-sha", "x-no-schema", "x-no-state" };
            foreach (var repo in buildCases)
            {
                var deps = Deps(repo);
                if (repo != "x-no-hash") deps = With(deps, "manifestSha256", new string('a', 64));
                if (repo == "x-stale-row") deps = With(deps, "freshness", "stale");
                if (repo == "x-empty-state") deps = With(deps, "freshness", "");
                if (repo == "x-row-sha") deps = With(deps, "buildCommitSha", sha2);
                if (repo == "x-invalid-sha")
                {
                    var malformed = System.Text.Json.Nodes.JsonNode.Parse(deps)!;
                    malformed["properties"]!["buildCommitSha"] = 123;
                    deps = malformed.ToJsonString();
                }
                var dir = Scan(repo, Site(repo), deps, ProjectAt(repo, site), Targets(repo, site, "net8.0"));
                if (repo == "x-missing-meta") continue;
                var proof = JsonSerializer.SerializeToNode(new ScanEstate.CacheMeta
                {
                    ScanMode = "worktree", IndexDepsJson = true, DepsFingerprint = "content-v1:" + new string('b', 64),
                    BuildFreshness = repo == "x-mtime" ? "fresh" : "fresh-by-build",
                    BuiltRevision = repo == "x-wrong-build" ? sha2 : "0000000000000000000000000000000000000001"
                })!.AsObject();
                if (repo == "x-no-schema") proof.Remove("schemaVersion");
                if (repo == "x-no-state") proof.Remove("staleScan");
                File.WriteAllText(Path.Combine(dir, "scan-estate.json"), proof.ToJsonString());
            }
            Scan("x-ok-nostructure", Site("x-ok-nostructure"), Beside("x-ok-nostructure")); // the scan inventories no project and no target at all
            // a declared reference of the same project, and a central pin
            Scan("x-decl-rev", Site("x-decl-rev"), At(Ref("x-decl-rev", site, 7, widget, "1.0.0", capable, declaration: "include"), sha2));
            Scan("x-decl-target", RefAt("x-decl-target", "net10.0"), With(Ref("x-decl-target", site, 7, widget, "1.0.0", capable, declaration: "include"), "targetFramework", "net8.0"));
            Scan("x-decl-ok", Site("x-decl-ok"), Ref("x-decl-ok", site, 7, widget, "1.0.0", capable, declaration: "include"));
            Scan("x-pin-rev", Ref("x-pin-rev", site, 6, widget, "", capable, declaration: "include"), At(Pin("x-pin-rev", "Directory.Packages.props", 3, widget, "1.0.0"), sha2));
            Scan("x-pin-ok", Ref("x-pin-ok", site, 6, widget, "", capable, declaration: "include"), Pin("x-pin-ok", "Directory.Packages.props", 3, widget, "1.0.0"));
            // An unversioned row added to an otherwise usable pair cannot silently join its lock.
            foreach (var repo in new[] { "x-extra", "x-two-extra", "x-only-unknown" })
            {
                var rev = repo == "x-only-unknown" ? "unknown" : placeholder;
                Scan(repo, At(Site(repo), rev), At(Beside(repo), repo == "x-two-extra" ? sha2 : rev),
                    At(Ref(repo, site, 9, "Sample.Other", "1.0.0", legacy), "unknown"),
                    ProjectAt(repo, site), Targets(repo, site, "net8.0"));
            }
            var all = new[] { "x-extra", "x-two-extra", "x-only-unknown", "x-lock-norev", "x-lock-rev2", "x-ref-norev", "x-ref-rev2", "x-owner-none", "x-owner-two", "x-owner-parent", "x-target-none", "x-target-unknown", "x-target-other", "x-row-target", "x-row-target-ok", "x-ok", "x-ok-multi", "x-ok-deps", "x-ok-nostructure", "x-decl-rev", "x-decl-target", "x-decl-ok", "x-pin-rev", "x-pin-ok" };
            var fx = Path.Combine(root, "fixtures-x", "corroboration"); Directory.CreateDirectory(fx);
            all = all.Union(buildCases).ToArray();
            if (IngestInto(fx, all) != 0) throw new Exception("ingest exited non-zero");
            var e = EvidenceOf(fx);
            var locks = JsonSerializer.Deserialize<LockfileRowsV2>(File.ReadAllText(Path.Combine(fx, "input", "lockfile-rows.v2.json")), Json)!;
            bool HasLocks(string repo) => locks.Repos.Any(r => r.Repo == repo && r.Rows.Count > 0);
            if (HasLocks("x-lock-norev") || HasLocks("x-ref-norev") || HasLocks("x-lock-rev2") || HasLocks("x-ref-rev2") || !HasLocks("x-ok"))
                bad.Add("lock evidence must survive only for the single-revision control");
            if (!HasLocks("x-only-unknown")) bad.Add("all-unversioned legacy locks were lost");
            if (HasLocks("x-extra") || CoverageOf(e, "x-extra")?.Gaps.Any(g => g.Contains("lock rows withheld", StringComparison.Ordinal)) != true)
                bad.Add("mixed evidence did not withhold locks with an explicit gap");
            if (HasLocks("x-two-extra") || CoverageOf(e, "x-two-extra")?.Gaps.Any(g => g.Contains("2 revisions", StringComparison.Ordinal)) != true)
                bad.Add("unversioned row masked a two-revision conflict");
            const string uq = "Project=unqualified/-/1/";
            foreach (var repo in new[] { "x-lock-norev", "x-lock-rev2", "x-owner-none", "x-owner-two", "x-owner-parent", "x-target-none", "x-target-unknown", "x-target-other", "x-ok-nostructure" })
                Want(repo, ShapeOf(e, repo), uq);
            Want("a reference row with no revision", ShapeOf(e, "x-ref-norev"), "Project=unqualified/-/norev/");
            Want("a reference row of another revision", ShapeOf(e, "x-ref-rev2"), "Project=unqualified/-/2/");
            Want("a row whose own target the lock row is not for", ShapeOf(e, "x-row-target"), "Project=unqualified/-/1/net8.0");
            Want("a lock row of another revision", ShapeOf(e, "x-ref-rev2"), "Project=unqualified/-/2/");
            Want("control: one project, one target", ShapeOf(e, "x-ok"), "Project=corroborated/-/1/");
            Want("control: a lock row for one of the project's targets", ShapeOf(e, "x-ok-multi"), "Project=corroborated/-/1/");
            Want("control: build output under the project's tree", ShapeOf(e, "x-ok-deps"), "Project=corroborated/-/1/");
            foreach (var repo in buildCases.Skip(1))
                Want(repo, ShapeOf(e, repo), "Project=unqualified/-/1/");
            Want("control: the row's own target", ShapeOf(e, "x-row-target-ok"), "Project=corroborated/-/1/net10.0");
            Want("a declaration at another revision", ShapeOf(e, "x-decl-rev"), "Project=unqualified/-/1/,Project=declared/-/2/");
            Want("a declaration for another target", ShapeOf(e, "x-decl-target"), "Project=unqualified/-/1/net10.0,Project=declared/-/1/net8.0");
            Want("control: a declaration of the same revision", ShapeOf(e, "x-decl-ok"), "Project=corroborated/-/1/,Project=declared/-/1/");
            Want("a pin at another revision", ShapeOf(e, "x-pin-rev"), "Project=declared/-/1/");
            Want("control: a pin of the same revision", ShapeOf(e, "x-pin-ok"), "Directory.Packages.props=derived/-/1/,Project=declared/-/1/");
            // the withdrawal is counted and named
            var gap = CoverageOf(e, "x-owner-two")?.Gaps.FirstOrDefault(g => g.Contains("cannot establish consumption", StringComparison.Ordinal)) ?? "";
            if (!gap.Contains("owner not established", StringComparison.Ordinal)) bad.Add($"the diagnostic must say why a row beside a resolved direct row is still not qualified (got [{gap}])");
            var gapRev = CoverageOf(e, "x-lock-norev")?.Gaps.FirstOrDefault(g => g.Contains("cannot establish consumption", StringComparison.Ordinal)) ?? "";
            if (!gapRev.Contains("revision unknown or different", StringComparison.Ordinal)) bad.Add($"the diagnostic must name an unknown revision (got [{gapRev}])");
            var gapTarget = CoverageOf(e, "x-target-other")?.Gaps.FirstOrDefault(g => g.Contains("cannot establish consumption", StringComparison.Ordinal)) ?? "";
            if (!gapTarget.Contains("target not applicable", StringComparison.Ordinal)) bad.Add($"the diagnostic must name a target that does not apply (got [{gapTarget}])");
            if (bad.Count > 0) throw new Exception($"{bad.Count} corroboration check(s) wrong: " + string.Join("; ", bad));
        });

        Case("ingest-rows (rows from different sources stay separate rows: a second snapshot at another revision, a row per target, a row per extractor — one site is read as the row that states more at ITS revision; a repository whose evidence spans revisions is unknown, unscheduled and named, and no checkout binds to it)", () =>
        {
            var bad = new List<string>();
            void Want(string what, string got, string want) { if (got != want) bad.Add($"{what}: [{got}] (want [{want}])"); }
            string Snap(string name, string repo, params string[] rows)
            {
                Scan(repo, rows);
                var dir = Path.Combine(root, "snapshots-rows", name); Directory.CreateDirectory(dir);
                foreach (var file in Directory.GetFiles(ScanDir(repo))) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
                var manifest = Path.Combine(dir, "scan-manifest.json");
                File.WriteAllText(manifest, File.ReadAllText(manifest).Replace($"\"scanId\":\"scan-{repo}\"", $"\"scanId\":\"scan-{name}\"", StringComparison.Ordinal));
                return dir;
            }
            const string twice = "x-two-revisions", perTfm = "x-two-targets", perScan = "x-two-extractors";
            var old1 = Snap("old", twice, At(Ref(twice, site, 6, widget, "1.0.0", legacy), placeholder), At(Lock(twice, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), placeholder), At(ProjectAt(twice, site), placeholder), At(Targets(twice, site, "net8.0"), placeholder));
            var new1 = Snap("new", twice, At(Ref(twice, site, 6, widget, "1.0.0", legacy), sha2), At(Lock(twice, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), sha2), At(ProjectAt(twice, site), sha2), At(Targets(twice, site, "net8.0"), sha2));
            Scan(perTfm, With(Ref(perTfm, site, 6, widget, "1.0.0", legacy), "targetFramework", "net8.0"), With(Ref(perTfm, site, 6, widget, "1.0.0", legacy), "targetFramework", "net10.0"),
                With(Lock(perTfm, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), "targetFramework", "net8.0"), With(Lock(perTfm, "src/packages.lock.json", 6, widget, "1.0.0", "direct"), "targetFramework", "net10.0"),
                ProjectAt(perTfm, site), Targets(perTfm, site, "net8.0", "net10.0"));
            var pinned1 = Snap("pinned", perScan, Ref(perScan, site, 6, widget, "1.0.0", legacy));
            var stated1 = Snap("stated", perScan, Ref(perScan, site, 6, widget, "1.0.0", capable, declaration: "include"));
            var own = Path.Combine(sidecars, "ownership-rows.json");
            File.WriteAllText(own, JsonSerializer.Serialize(new { schemaVersion = "ownership.v0", selfTeamId = "team-apps", ownerships = new[] { twice, perTfm, perScan, "lib-producer" }.Select(r => new { repo = r, team = "team-apps" }) }));
            string Ingested(string name, params string[] scans)
            {
                var dir = Path.Combine(root, "fixtures-rows", name); Directory.CreateDirectory(dir);
                var prior = Ingest.ExplicitDeclaration;
                Ingest.ExplicitDeclaration = (extractor, props) => extractor == capable && props is not null && props.TryGetValue("syntheticDeclaration", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                try { if (Ingest.Run([.. scans, ScanDir("lib-producer")], dir, Path.Combine(sidecars, "producer-evidence.v0.json"), own, Path.Combine(sidecars, "delta.json")) != 0) throw new Exception($"ingest exited non-zero ({name})"); }
                finally { Ingest.ExplicitDeclaration = prior; }
                return dir;
            }
            // ---- two revisions of one repository, in either directory order ----
            foreach (var oldFirst in new[] { true, false })
            {
                var label = oldFirst ? "older snapshot first" : "newer snapshot first";
                var fx = Ingested(oldFirst ? "rev-old-first" : "rev-new-first", oldFirst ? [old1, new1] : [new1, old1]);
                var onDisk = EvidenceOf(fx).Facts.Where(f => f.Repo == twice && f.PackageId == widget).OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).Select(f => $"{f.Eligibility}/{(string.IsNullOrEmpty(f.CommitSha) ? "norev" : f.CommitSha[^1])}").Order(StringComparer.Ordinal).ToList(); // the file keeps the rows in the order it read them
                Want($"{label}: on disk, one row per revision", string.Join(",", onDisk), "corroborated/1,corroborated/2");
                var plan = PlanOf(fx);
                if (ClassOf(plan, twice) == "affected") bad.Add($"{label}: a repository whose evidence spans revisions must not be classified from it (got affected)");
                if (ClassOf(plan, twice) != "unknown") bad.Add($"{label}: the repository must read unknown (got {ClassOf(plan, twice)})");
                if (plan.Waves.SelectMany(w => w.ReleaseUnits).Any(u => u.Repo == twice)) bad.Add($"{label}: the repository must not be scheduled");
                var gap = plan.Uncertainty.Gaps.FirstOrDefault(g => g.Subject == $"{twice} revision") ?? throw new Exception($"{label}: no revision gap (got [{string.Join(" | ", plan.Uncertainty.Gaps.Select(g => g.Subject))}])");
                if (!gap.Detail.Contains(placeholder[..12], StringComparison.Ordinal) || !gap.Detail.Contains(sha2[..12], StringComparison.Ordinal) || !gap.Detail.Contains("Ingest one snapshot", StringComparison.Ordinal)) bad.Add($"{label}: the gap must name both revisions and the fix (got [{gap.Detail}])");
                var outDir = Path.Combine(root, "apply-rows", oldFirst ? "a" : "b");
                var (rc, err) = Captured(() => Apply.Run(fx, Checkout(twice, (site, Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />"))), outDir));
                if (rc != Apply.RefusalExit || !err.Contains("spans revisions", StringComparison.Ordinal) || Directory.Exists(outDir)) bad.Add($"{label}: no checkout may bind to two revisions (got {rc}: {err.Trim()})");
            }
            // ---- a row per target at one line ----
            {
                var fx = Ingested("targets", [ScanDir(perTfm)]);
                var rows = EvidenceOf(fx).Facts.Where(f => f.Repo == perTfm && f.PackageId == widget).OrderBy(f => f.Tfm, StringComparer.Ordinal).Select(f => $"{f.Eligibility}/{f.Tfm}").ToList();
                Want("two targets, two rows", string.Join(",", rows), "corroborated/net10.0,corroborated/net8.0"); // ordinal by target: what is preserved is that both are there
                if (ClassOf(PlanOf(fx), perTfm) != "affected") bad.Add("a repository whose rows are per target is a consumer");
            }
            // ---- two extractors, one revision, either directory order ----
            foreach (var pinnedFirst in new[] { true, false })
            {
                var label = pinnedFirst ? "unstating snapshot first" : "stating snapshot first";
                var fx = Ingested(pinnedFirst ? "scan-pinned-first" : "scan-stated-first", pinnedFirst ? [pinned1, stated1] : [stated1, pinned1]);
                var onDisk = EvidenceOf(fx).Facts.Where(f => f.Repo == perScan && f.PackageId == widget).Select(f => $"{f.Eligibility}/{f.Operation ?? "-"}").OrderBy(x => x, StringComparer.Ordinal).ToList();
                Want($"{label}: on disk, one row per extractor", string.Join(",", onDisk), "corroborated/-,declared/-");
                var engine = LoadEngine(fx);
                Want($"{label}: read as one site", string.Join(",", engine.FactsView.GetValueOrDefault(perScan, []).Concat(engine.UnqualifiedView.GetValueOrDefault(perScan, [])).Select(f => $"{f.ConstraintSource}={f.Eligibility}/{f.Operation ?? "-"}")), "Project=declared/-");
                if (engine.SourceRowsView.GetValueOrDefault(perScan, []).Count != 2) bad.Add($"{label}: both source rows must stay on disk as ingested (got {engine.SourceRowsView.GetValueOrDefault(perScan, []).Count})");
                var gaps = CoverageOf(EvidenceOf(fx), perScan)?.Gaps ?? [];
                if (gaps.Any(g => g.Contains("cannot establish consumption", StringComparison.Ordinal))) bad.Add($"{label}: a site the newer scan states is not diagnosed from the older scan's row (got [{string.Join(" | ", gaps)}])");
                if (ClassOf(PlanOf(fx), perScan) != "affected") bad.Add($"{label}: the site is a consumer");
            }
            if (bad.Count > 0) throw new Exception($"{bad.Count} row check(s) wrong: " + string.Join("; ", bad));
        });

        // ---- item 2: which site a project's resolution goes through. Read from the verified checkout in MSBuild's own
        // evaluation order — every rule measured against MSBuild and a real restore — or refused by name. A site is an
        // edit only when it is THE site a project resolves the package through.
        {
            string[] Group(params string[] items) => ["  <ItemGroup>", .. items.Select(i => "    " + i), "  </ItemGroup>"];
            string[] SdkProj(params string[] body) => ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", .. body, "</Project>", ""];
            string[] Props(params string[] body) => ["<Project>", .. body, "</Project>", ""];
            string[] PinFile(params string[] pins) => ["<Project>", "  <PropertyGroup>", "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>", "  </PropertyGroup>", .. Group(pins), "</Project>", ""]; // the pins sit from line 6
            string Include(string version = "", string? extra = null, string id = widget) => $"<PackageReference Include=\"{id}\"{(version.Length > 0 ? $" Version=\"{version}\"" : "")}{extra} />";
            string Update(string version = "", string? extra = null) => $"<PackageReference Update=\"{widget}\"{(version.Length > 0 ? $" Version=\"{version}\"" : "")}{extra} />";
            // a reference row the scan states (owner and site may differ), and an operation row it keeps for audit
            string RefAt(string repo, string file, int line, string version, string? project = null, string? versionOverride = null, string? declaration = null, string extractor = legacy, string id = widget)
            {
                var props = new Dictionary<string, string>();
                if (version.Length > 0) props["version"] = version;
                if (versionOverride is not null) props["versionOverride"] = versionOverride;
                if (declaration is not null) props["syntheticDeclaration"] = declaration;
                return Row(repo, "PackageReferenced", file, line, id, props, "ProjectFileExtractor", extractor, project);
            }
            string OpAt(string repo, string file, int line, string project, string version = "", string? versionOverride = null, string operation = "Update", string reason = "modification", string? guards = null)
            {
                var props = new Dictionary<string, string> { ["operation"] = operation, ["reason"] = reason, ["dependencyScope"] = "unknown" };
                if (guards is not null) props["guards"] = guards;
                if (version.Length > 0) props["version"] = version;
                if (versionOverride is not null) props["versionOverride"] = versionOverride;
                return Row(repo, "NuGetPackageOperation", file, line, widget, props, "ProjectFileExtractor", capable, project);
            }
            void Consumer(string repo, string project, string? lockfile = null, string id = widget)
            {
                lockfile ??= project[..project.LastIndexOf('/')] + "/packages.lock.json"; // a lock file sits in its project's own directory, as NuGet writes it
                Scan(repo, [.. File.ReadAllLines(Path.Combine(ScanDir(repo), "facts.ndjson")), Lock(repo, lockfile, 5, id, "1.0.0", "direct"), ProjectAt(repo, project), Targets(repo, project, "net8.0")]);
            }
            // what ua apply --repo does with the repository's evidence and this checkout: its edits, its note, and its exit
            (string Edits, string Note, int Exit, string Error) Run(string repo, params (string Rel, string[] Lines)[] files)
            {
                var outDir = Path.Combine(root, "apply-owner", repo);
                var rc = 0;
                var error = StderrOf(() => rc = Apply.Run(BindFixture("owner-" + repo, repo), Checkout(repo, files), outDir));
                if (rc != 0) return ("", "", rc, error);
                var units = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "apply.v1.json"))).RootElement.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == repo).ToList();
                return (string.Join(" ; ", units.SelectMany(u => u.GetProperty("edits").EnumerateArray()).Select(e => $"{e.GetProperty("path")}:{e.GetProperty("line")} {e.GetProperty("oldVersion")}->{e.GetProperty("newVersion")}")),
                        string.Join(" | ", units.Select(u => u.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "")), 0, "");
            }
            const string conditional = "  <ItemGroup Condition=\" '$(UseWidget)' == 'true' \">";
            var sharedPin = PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />", "<PackageVersion Include=\"Example.Other\" Version=\"1.0.0\" />");

            // ---- the seven shapes that reproduced against the committed engine (each a reported edit that moved nothing),
            // and what stands in for them: a named refusal, or the one site the project really resolves through ----
            Case("ownership-refused (a site is an edit only when it is THE site a project resolves the package through, as the verified checkout shows it in MSBuild's evaluation order; where that cannot be established the site is refused by name — two imported declarations, a VersionOverride outranked by a later Update Version, a root pin that does not govern, a conditional, removed or Target-scoped declaration, a Version beside a pin, a duplicate pin, an SDK or an import ua cannot read, a shared pin with one project unresolved, and a reference the scan states is not a modification)", () =>
            {
                var bad = new List<string>();
                void Want(string what, (string Edits, string Note, int Exit, string Error) got, string edits, params string[] note)
                {
                    if (got.Exit != 0) { bad.Add($"{what}: apply exited {got.Exit} — {got.Error}"); return; }
                    if (got.Edits != edits) bad.Add($"{what}: edits [{got.Edits}] (want [{edits}])");
                    foreach (var text in note) if (!got.Note.Contains(text, StringComparison.Ordinal)) bad.Add($"{what}: the note must say [{text}] (got [{got.Note}])");
                }
                // two imported declarations: MSBuild keeps both items and NuGet resolves from the LOWEST, whichever file is imported last
                Scan("w-imports", RefAt("w-imports", "src/Shared/A.props", 3, "1.1.0", "src/App/App.csproj"), RefAt("w-imports", "src/Shared/B.props", 3, "1.2.0", "src/App/App.csproj"));
                Consumer("w-imports", "src/App/App.csproj");
                Want("two imported declarations", Run("w-imports",
                    ("src/App/App.csproj", SdkProj("  <Import Project=\"..\\Shared\\A.props\" />", "  <Import Project=\"..\\Shared\\B.props\" />")),
                    ("src/Shared/A.props", Props(Group(Include("1.1.0")))), ("src/Shared/B.props", Props(Group(Include("1.2.0"))))),
                    "", "declared twice", "src/Shared/A.props:3 1.1.0", "src/Shared/B.props:3 1.2.0");
                // Include VersionOverride, then an ordinary Update Version: the item keeps both and restore asks for the override
                foreach (var (repo, files, rows) in new (string, (string Rel, string[] Lines)[], string[])[]
                {
                    ("w-override", [("src/App.csproj", SdkProj(Group(Include("", $" VersionOverride=\"1.1.0\""), Update("1.2.0"))))],
                        [RefAt("w-override", site, 6, "", site, versionOverride: "1.1.0", declaration: "include", extractor: capable), OpAt("w-override", site, 7, site, "1.2.0")]),
                    ("w-override-cpm", [("src/App.csproj", SdkProj(Group(Include("", $" VersionOverride=\"1.1.0\""), Update("1.2.0")))), ("Directory.Packages.props", PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />"))],
                        [RefAt("w-override-cpm", site, 6, "", site, versionOverride: "1.1.0", declaration: "include", extractor: capable), OpAt("w-override-cpm", site, 7, site, "1.2.0"), Pin("w-override-cpm", "Directory.Packages.props", 6, widget, "1.0.0")]),
                })
                {
                    Scan(repo, rows); Consumer(repo, site);
                    Want(repo, Run(repo, files), $"{site}:6 1.1.0->2.0.0", $"{site}:7 1.2.0");
                }
                // a nested Directory.Packages.props governs the project; the root pin does not
                Scan("w-nested", RefAt("w-nested", "src/sub/App.csproj", 6, ""), Pin("w-nested", "Directory.Packages.props", 6, widget, "1.0.0"), Pin("w-nested", "src/sub/Directory.Packages.props", 6, widget, "1.5.0"));
                Consumer("w-nested", "src/sub/App.csproj");
                Want("a nested pin governs", Run("w-nested", ("src/sub/App.csproj", SdkProj(Group(Include()))), ("src/sub/Directory.Packages.props", PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.5.0\" />")), ("Directory.Packages.props", PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />"))),
                    "src/sub/Directory.Packages.props:6 1.5.0->2.0.0", "Directory.Packages.props:6 1.0.0");
                // the base of an Update is conditional, removed, or inside a Target: nothing is in effect where the Update is evaluated
                Scan("w-cond", RefAt("w-cond", site, 6, "1.0.0"), RefAt("w-cond", site, 9, "1.1.0"));
                Consumer("w-cond", site);
                Want("a conditional declaration", Run("w-cond", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", conditional, "    " + Include("1.0.0"), "  </ItemGroup>", .. Group(Update("1.1.0")), "</Project>", ""])),
                    "", "conditional", $"{site}:6 1.0.0", $"{site}:9 1.1.0");
                Scan("w-removed", RefAt("w-removed", site, 6, "1.0.0"), RefAt("w-removed", site, 10, "1.1.0"));
                Consumer("w-removed", site);
                Want("a removed declaration", Run("w-removed", (site, SdkProj(["  <ItemGroup>", "    " + Include("1.0.0"), $"    <PackageReference Remove=\"{widget}\" />", "  </ItemGroup>", .. Group(Update("1.1.0"))]))),
                    "", "removed", $"{site}:10 1.1.0");
                Scan("w-target", RefAt("w-target", site, 6, "1.0.0"), RefAt("w-target", site, 9, "1.1.0"));
                Consumer("w-target", site);
                Want("a declaration inside a Target", Run("w-target", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <Target Name=\"Late\">", "    " + Include("1.0.0"), "  </Target>", .. Group(Update("1.1.0")), "</Project>", ""])),
                    "", "inside a Target", $"{site}:9 1.1.0");
                // a Version on the reference beside a central pin: restore refuses it (NU1008); a package pinned twice: NuGet takes the lowest
                Scan("w-cpmversion", RefAt("w-cpmversion", site, 6, "1.1.0"), Pin("w-cpmversion", "Directory.Packages.props", 6, widget, "1.0.0"));
                Consumer("w-cpmversion", site);
                Want("a Version under central package management", Run("w-cpmversion", (site, SdkProj(Group(Include("1.1.0")))), ("Directory.Packages.props", PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />"))),
                    "", "under central package management", $"{site}:6 1.1.0");
                Scan("w-pindup", RefAt("w-pindup", site, 6, ""), Pin("w-pindup", "Directory.Packages.props", 6, widget, "1.0.0"), Pin("w-pindup", "Directory.Packages.props", 7, widget, "1.5.0"));
                Consumer("w-pindup", site);
                Want("a package pinned twice", Run("w-pindup", (site, SdkProj(Group(Include()))), ("Directory.Packages.props", PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />", $"<PackageVersion Include=\"{widget}\" Version=\"1.5.0\" />"))),
                    "", "pinned twice", "Directory.Packages.props:6 1.0.0", "Directory.Packages.props:7 1.5.0");
                // one element naming two packages carries one version for both: editing it for one moves the other
                Scan("w-list", RefAt("w-list", site, 6, "1.0.0"));
                Consumer("w-list", site);
                Want("a list in one element", Run("w-list", (site, SdkProj(Group($"<PackageReference Include=\"Example.Core;{widget}\" Version=\"1.0.0\" />")))),
                    "", "names 2 packages in one element", $"{site}:6 1.0.0");
                // a reference the scan states is an asset filter, not a modification: MSBuild evaluates the line and restore would
                // move it — and ua has no reviewed reading of what the scan states, so the site is refused on the scan's word,
                // though the checkout settles the project for the package (before: the claimed row skipped that finding)
                Scan("w-assetfilter", OpAt("w-assetfilter", site, 6, site, "1.0.0", operation: "Include", reason: "asset-filter"));
                Consumer("w-assetfilter", site);
                Want("an asset filter", Run("w-assetfilter", (site, SdkProj(Group(Include("1.0.0", " ExcludeAssets=\"all\""))))),
                    "", "the scan states asset-filter for this site and ua has no reviewed reading of it", $"{site}:6 1.0.0");
                // a version written as a child element on its own line, and it is the site in effect: the evaluation finds it
                // and names the site, and the site verifier — which reads the value in the element's own tag — refuses the
                // run. Fail-closed and unchanged; a site-level refusal is an open item (contract §27.9)
                Scan("w-valueline", RefAt("w-valueline", site, 6, "1.0.0", site, declaration: "include", extractor: capable), OpAt("w-valueline", site, 8, site, "1.1.0"), OpAt("w-valueline", site, 11, site, versionOverride: "1.2.0"));
                Consumer("w-valueline", site);
                var ownLine = Run("w-valueline", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <ItemGroup>",
                    "    " + Include("1.0.0"), $"    <PackageReference Update=\"{widget}\">", "      <Version>1.1.0</Version>", "    </PackageReference>",
                    $"    <PackageReference Update=\"{widget}\">", "      <VersionOverride>1.2.0</VersionOverride>", "    </PackageReference>", "  </ItemGroup>", "</Project>", ""]));
                var ownLineOut = Path.Combine(root, "apply-owner", "w-valueline");
                if (ownLine.Exit != 6 || (Directory.Exists(ownLineOut) && File.Exists(Path.Combine(ownLineOut, "apply.v1.json"))))
                    bad.Add($"a value on its own line that is the site in effect must refuse the run and write nothing (exit {ownLine.Exit})");
                // a row that carries guards states what ua has no reviewed reading of, whatever its reason
                Scan("w-guardsonly", OpAt("w-guardsonly", site, 6, site, "1.0.0", operation: "Include", guards: "PackageReference:configuration"));
                Consumer("w-guardsonly", site);
                Want("guards on a row", Run("w-guardsonly", (site, SdkProj(Group(Include("1.0.0"))))),
                    "", "the scan states guards for this site and ua has no reviewed reading of them (guards: PackageReference:configuration)", $"{site}:6 1.0.0");
                // evidence that states another operation at the site than the checkout does is stale evidence: the run refuses,
                // and nothing is written (before: the claimed row was edited on the checkout's word alone)
                Scan("w-opmismatch", OpAt("w-opmismatch", site, 6, site, "1.0.0"));
                Consumer("w-opmismatch", site);
                var mismatch = Run("w-opmismatch", (site, SdkProj(Group(Include("1.0.0")))));
                var mismatchOut = Path.Combine(root, "apply-owner", "w-opmismatch");
                if (mismatch.Exit != 6 || (Directory.Exists(mismatchOut) && File.Exists(Path.Combine(mismatchOut, "apply.v1.json"))))
                    bad.Add($"evidence that states an Update where the checkout states an Include must refuse the run and write nothing (exit {mismatch.Exit}; {mismatch.Error})");
                // a Choose picks its branches by conditions ua does not read
                Scan("w-choose", RefAt("w-choose", site, 8, "1.0.0"));
                Consumer("w-choose", site);
                Want("a Choose", Run("w-choose", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <Choose>", "    <When Condition=\" '$(UseWidget)' == 'true' \">", "      <ItemGroup>", "        " + Include("1.0.0"), "      </ItemGroup>", "    </When>", "  </Choose>", "</Project>", ""])),
                    "", "uses Choose", $"{site}:8 1.0.0");
                // an SDK ua does not read may add package references; an import written with a property cannot be followed
                Scan("w-sdk", RefAt("w-sdk", site, 6, "1.0.0"));
                Consumer("w-sdk", site);
                Want("an SDK ua does not read", Run("w-sdk", (site, ["<Project Sdk=\"MSTest.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", .. Group(Include("1.0.0")), "</Project>", ""])),
                    "", "SDK ua does not read (MSTest.Sdk)", $"{site}:6 1.0.0");
                Scan("w-fancy", RefAt("w-fancy", site, 7, "1.0.0"));
                Consumer("w-fancy", site);
                Want("an import ua cannot follow", Run("w-fancy", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <Import Project=\"$(SolutionDir)build\\common.props\" />", .. Group(Include("1.0.0")), "</Project>", ""])),
                    "", "cannot follow", $"{site}:7 1.0.0");
                // a shared pin with one project unresolved is blocked; a site inside another project's own file is still an edit
                Scan("w-shared", RefAt("w-shared", "src/A/A.csproj", 6, ""), RefAt("w-shared", "src/B/B.csproj", 6, ""), RefAt("w-shared", "src/C/C.csproj", 6, "", versionOverride: "1.0.0"), Pin("w-shared", "Directory.Packages.props", 6, widget, "1.0.0"));
                Consumer("w-shared", "src/A/A.csproj"); Consumer("w-shared", "src/B/B.csproj"); Consumer("w-shared", "src/C/C.csproj");
                Want("a shared pin with an unresolved project", Run("w-shared",
                    ("Directory.Packages.props", sharedPin),
                    ("src/A/A.csproj", SdkProj(Group(Include()))),
                    ("src/B/B.csproj", ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", conditional, "    " + Include(), "  </ItemGroup>", "</Project>", ""]),
                    ("src/C/C.csproj", SdkProj(Group(Include("", $" VersionOverride=\"1.0.0\""))))),
                    "src/C/C.csproj:6 1.0.0->2.0.0", "shared", "src/B/B.csproj", "Directory.Packages.props:6 1.0.0");
                if (bad.Count > 0) throw new Exception($"{bad.Count} ownership check(s) wrong: " + string.Join("; ", bad));
            });

            Case("ownership-established (the site a project really resolves the package through is the one edited, in MSBuild's evaluation order — a declaration in a followed import, written from the importing file's own directory too; a later VersionOverride; an Update in Directory.Build.targets, which applies, and not one in Directory.Build.props, which does not; a superseded value a scan reports on its own line, kept by name; a central pin bound by NuGet identity) — the same before and after this round", () =>
            {
                var bad = new List<string>();
                void Want(string what, (string Edits, string Note, int Exit, string Error) got, string edits, params string[] note)
                {
                    if (got.Exit != 0) { bad.Add($"{what}: apply exited {got.Exit} — {got.Error}"); return; }
                    if (got.Edits != edits) bad.Add($"{what}: edits [{got.Edits}] (want [{edits}])");
                    foreach (var text in note) if (!got.Note.Contains(text, StringComparison.Ordinal)) bad.Add($"{what}: the note must say [{text}] (got [{got.Note}])");
                }
                foreach (var (repo, import) in new[] { ("w-import", "..\\Shared\\A.props"), ("w-thisdir", "$(MSBuildThisFileDirectory)..\\Shared\\A.props") })
                {
                    Scan(repo, RefAt(repo, "src/Shared/A.props", 3, "1.1.0", "src/App/App.csproj"));
                    Consumer(repo, "src/App/App.csproj");
                    Want(repo, Run(repo, ("src/App/App.csproj", SdkProj($"  <Import Project=\"{import}\" />")), ("src/Shared/A.props", Props(Group(Include("1.1.0"))))),
                        "src/Shared/A.props:3 1.1.0->2.0.0");
                }
                // a later Update sets the metadata in effect: VersionOverride outranks the Version the declaration carries
                Scan("w-override-order", RefAt("w-override-order", site, 6, "1.0.0", site, declaration: "include", extractor: capable), OpAt("w-override-order", site, 7, site, versionOverride: "1.1.0"));
                Consumer("w-override-order", site);
                Want("a later VersionOverride", Run("w-override-order", (site, SdkProj(Group(Include("1.0.0"), Update("", $" VersionOverride=\"1.1.0\""))))),
                    $"{site}:7 1.1.0->2.0.0", $"{site}:6 1.0.0");
                // a scan may report a metadata value on the line it stands on — a child element, not an attribute. A superseded
                // one reported that way is kept by name: no element begins on that line, and that is not stale evidence
                Scan("w-valueline-kept", RefAt("w-valueline-kept", site, 6, "1.0.0", site, declaration: "include", extractor: capable), OpAt("w-valueline-kept", site, 8, site, "1.1.0"), OpAt("w-valueline-kept", site, 10, site, versionOverride: "1.2.0"));
                Consumer("w-valueline-kept", site);
                Want("a superseded value on its own line", Run("w-valueline-kept", (site, ["<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", "    <TargetFramework>net8.0</TargetFramework>", "  </PropertyGroup>", "  <ItemGroup>",
                    "    " + Include("1.0.0"), $"    <PackageReference Update=\"{widget}\">", "      <Version>1.1.0</Version>", "    </PackageReference>", "    " + Update("", $" VersionOverride=\"1.2.0\""), "  </ItemGroup>", "</Project>", ""])),
                    $"{site}:10 1.2.0->2.0.0", $"{site}:8 1.1.0", $"{site}:6 1.0.0", $"resolves Example.Widget through {site}:10, not here");
                // Directory.Build.targets is imported after the project: its Update applies. Directory.Build.props is imported before it: its Update finds nothing.
                foreach (var (repo, path, body) in new[] {
                    ("sample-near", "src/Directory.Build.targets", "<Project />"),
                    ("sample-chain", "src/Directory.Build.targets", "<Project><Import Project=\"../Directory.Build.targets\" /></Project>"),
                    ("sample-off", "src/Directory.Build.props", "<Project><PropertyGroup><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets></PropertyGroup></Project>") })
                {
                    Scan(repo, RefAt(repo, site, 6, "1.0.0"), RefAt(repo, "Directory.Build.targets", 3, "1.2.0"));
                    Consumer(repo, site);
                    var observed = Run(repo, (site, SdkProj(Group(Include("1.0.0")))), ("Directory.Build.targets", Props(Group(Update("1.2.0")))), (path, new[] { body }));
                    if (repo == "sample-off") Want(repo, observed, "", "custom implicit imports");
                    else Want(repo, observed, repo == "sample-chain" ? "Directory.Build.targets:3 1.2.0->2.0.0" : $"{site}:6 1.0.0->2.0.0");
                }
                foreach (var repo in new[] { "sample-child", "sample-dual" })
                {
                    Scan(repo, RefAt(repo, site, 6, "1.0.0"));
                    Consumer(repo, site);
                    var row = repo == "sample-child" ? $"<PackageReference Include=\"{widget}\"><Version Condition=\"false\">1.0.0</Version></PackageReference>"
                        : Include("1.0.0") + Update("1.0.0");
                    Want(repo, Run(repo, (site, SdkProj(Group(row)))), "", repo == "sample-child" ? "ambiguous version metadata" : "one package element");
                }
                Scan("w-dbt", RefAt("w-dbt", site, 6, "1.0.0"), RefAt("w-dbt", "Directory.Build.targets", 3, "1.1.0"));
                Consumer("w-dbt", site);
                Want("an Update in Directory.Build.targets", Run("w-dbt", (site, SdkProj(Group(Include("1.0.0")))), ("Directory.Build.targets", Props(Group(Update("1.1.0"))))),
                    "Directory.Build.targets:3 1.1.0->2.0.0", $"{site}:6 1.0.0");
                Scan("w-dbp", RefAt("w-dbp", "Directory.Build.props", 3, "1.1.0"), RefAt("w-dbp", site, 6, "1.0.0"));
                Consumer("w-dbp", site);
                Want("an Update in Directory.Build.props", Run("w-dbp", ("Directory.Build.props", Props(Group(Update("1.1.0")))), (site, SdkProj(Group(Include("1.0.0"))))),
                    $"{site}:6 1.0.0->2.0.0", "Directory.Build.props:3 1.1.0");
                // a central pin is bound by NuGet package identity — the files spell the id in lowercase and the package is
                // Example.Widget — and a look-alike beside it is not touched. The evidence spells the id as the files do.
                var lower = widget.ToLowerInvariant();
                Scan("w-pincase", RefAt("w-pincase", site, 6, "", id: lower), Pin("w-pincase", "Directory.Packages.props", 6, lower, "1.0.0"));
                Consumer("w-pincase", site, id: lower);
                var pincase = Run("w-pincase", (site, SdkProj(Group(Include(id: lower)))),  ("Directory.Packages.props", PinFile($"<PackageVersion Include=\"{lower}\" Version=\"1.0.0\" />", "<PackageVersion Include=\"Example.Other\" Version=\"1.0.0\" />")));
                Want("a central pin bound by identity", pincase, "Directory.Packages.props:6 1.0.0->2.0.0");
                // the reading itself, asked directly of the checkout: the pin in either spelling, the look-alike never
                var read = Effective.Of(new BoundCheckout(BoundCheckout.Canonicalize(Path.Combine(root, "checkouts", "w-pincase"), new RealCheckoutFiles())!, "w-pincase", new string('0', 39) + "1", "test", true, new RealCheckoutFiles()));
                var bound = read.Of(site, widget.ToUpperInvariant());
                if (bound.Site is not { Path: "Directory.Packages.props", Line: 6, Kind: "E2", Version: "1.0.0" } || bound.Why is not null) bad.Add($"a central pin bound by identity: the reading is {(bound.Site is { } bs ? $"{bs.At} {bs.Kind} {bs.Version}" : "no site")} {bound.Why} (want Directory.Packages.props:6 E2 1.0.0)");
                if (read.Of(site, "Example.Other").Site is not null) bad.Add("a central pin bound by identity: the project was read as resolving Example.Other, which it does not reference");
                if (read.Of(site, "Example.Widget.Extensions") is { Site: not null }) bad.Add("a central pin bound by identity: the look-alike was read as the package");
                // a site in a file every project around it imports is reported as shared; one in a project's own file is not
                string SharedOf(string repo)
                {
                    var all = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "apply-owner", repo, "apply.v1.json"))).RootElement.GetProperty("waves").EnumerateArray()
                        .SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == repo).SelectMany(u => u.GetProperty("edits").EnumerateArray()).ToList();
                    return all.Count == 1 ? (all[0].TryGetProperty("shared", out var shared) && shared.ValueKind == JsonValueKind.True ? "true" : "false") : $"{all.Count} edit(s)";
                }
                if (SharedOf("w-dbt") != "true") bad.Add($"an Update in Directory.Build.targets: an edit outside any project's own file must be reported as shared (got {SharedOf("w-dbt")})");
                if (SharedOf("w-import") != "true") bad.Add($"a declaration in an imported file: an edit outside any project's own file must be reported as shared (got {SharedOf("w-import")})");
                if (SharedOf("w-override-order") != "false") bad.Add($"a later VersionOverride: an edit in a project's own file is not shared (got {SharedOf("w-override-order")})");
                if (bad.Count > 0) throw new Exception($"{bad.Count} ownership check(s) wrong: " + string.Join("; ", bad));
            });

            Case("ownership-unlisted (a site outside every project's own file may govern any project, so it is an edit only when the checkout's project files could ALL be listed and every one of them read for the package: a linked directory ua does not follow blocks it by name, and the same tree without the link is an edit) — the rule and the reader's own account, asked directly", () =>
            {
                var bad = new List<string>();
                Scan("w-link", RefAt("w-link", "src/A/A.csproj", 6, ""), Pin("w-link", "Directory.Packages.props", 6, widget, "1.0.0"));
                Consumer("w-link", "src/A/A.csproj");
                var engine = LoadEngine(BindFixture("owner-w-link", "w-link"));
                var rows = engine.ApplyFacts("w-link").ToList();
                string Outside = "linked is a link and was not followed";
                // the repository: a central pin, one project that takes the package from it, and a directory that is a link to a tree outside it
                var tree = Path.Combine(root, "plain", "w-link"); Directory.CreateDirectory(Path.Combine(tree, "src", "A"));
                File.WriteAllLines(Path.Combine(tree, "Directory.Packages.props"), PinFile($"<PackageVersion Include=\"{widget}\" Version=\"1.0.0\" />"));
                File.WriteAllLines(Path.Combine(tree, "src", "A", "A.csproj"), SdkProj(Group(Include())));
                var outside = Path.Combine(root, "outside", "w-link"); Directory.CreateDirectory(outside);
                File.WriteAllLines(Path.Combine(outside, "B.csproj"), SdkProj(Group(Include("1.5.0"))));
                string? linked = null;
                try { linked = Directory.CreateSymbolicLink(Path.Combine(tree, "linked"), outside)?.FullName; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine("note: ownership-unlisted: this platform does not let the suite create a symbolic link; the linked-directory check was not run"); }
                BoundCheckout Bound() => new(BoundCheckout.Canonicalize(tree, new RealCheckoutFiles())!, "w-link", new string('0', 39) + "1", "test", true, new RealCheckoutFiles());
                if (linked is not null)
                {
                    var gaps = Bound().ProjectListingGaps();
                    if (!gaps.Contains(Outside, StringComparer.Ordinal)) bad.Add($"the reader must name the directory it did not follow (got [{string.Join(" | ", gaps)}])");
                    var (owners, _, _, refused) = Apply.EffectiveOwners("w-link", widget, rows, [], Bound(), null);
                    if (owners.Count != 0 || !refused.List.Any(r => r.StartsWith("Directory.Packages.props:6 1.0.0 — the site is shared, and the checkout's project files could not all be listed (" + Outside + ")", StringComparison.Ordinal)))
                        bad.Add($"a shared pin is an edit while a project may hide behind a link (got {owners.Count} owner(s); refused [{string.Join(" | ", refused.List)}])");
                    Directory.Delete(linked);
                }
                // the same tree with nothing left unfollowed: the one project resolves the package through the pin, and the pin is the edit
                if (Bound().ProjectListingGaps().Count != 0) bad.Add($"a tree with no link and no unreadable directory must list whole (got [{string.Join(" | ", Bound().ProjectListingGaps())}])");
                var (owners2, _, _, refused2) = Apply.EffectiveOwners("w-link", widget, rows, [], Bound(), null);
                if (owners2.Count != 1 || owners2[0].Path != "Directory.Packages.props" || owners2[0].Line != 6 || refused2.List.Count != 0)
                    bad.Add($"without the link the pin must be the one edit (got {owners2.Count} owner(s) [{string.Join(", ", owners2.Select(o => $"{o.Path}:{o.Line}"))}]; refused [{string.Join(" | ", refused2.List)}])");
                if (bad.Count > 0) throw new Exception($"{bad.Count} unlisted check(s) wrong: " + string.Join("; ", bad));
            });
        }

        // ---- item 3: one rule for every consumer of edit derivation. No verified checkout, no edit ----
        if (OperatingSystem.IsWindows()) Console.WriteLine("note: the one-rule cases run where the suite's shells are POSIX; skipped on Windows");
        else
        {
            // a clone of a bare repository, at a commit of its own: the checkout `ua update --apply` and `ua push` write in
            string Git(string dir, params string[] args)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", dir }.Concat(args)) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = System.Diagnostics.Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception($"git {string.Join(' ', args)} exited {p.ExitCode}: {e.Trim()}");
                return o;
            }
            string[] identity = ["-c", "user.name=ua-selftest", "-c", "user.email=ua@example.invalid"];
            string Clone(string repo, params (string Rel, string[] Lines)[] files) // -> the clone, whose HEAD the repository's scans then state
            {
                var gitRoot = Path.Combine(root, "git-rule", repo); Directory.CreateDirectory(gitRoot);
                var bare = Path.Combine(gitRoot, repo + ".git"); Git(gitRoot, "init", "-q", "--bare", bare);
                var clone = Path.Combine(root, "checkouts", repo); // ua update finds it as <repos-root>/<repo>
                Git(gitRoot, "clone", "-q", bare, clone);
                foreach (var (rel, lines) in files) { var full = Path.Combine(clone, rel); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllLines(full, lines); }
                Git(clone, [.. identity, "add", "-A"]); Git(clone, [.. identity, "commit", "-q", "-m", "init"]);
                Git(clone, "branch", "-M", "main"); // the base branch ua push is pointed at
                var head = Git(clone, "rev-parse", "HEAD").Trim();
                foreach (var f in new[] { "facts.ndjson", "scan-manifest.json" }) File.WriteAllText(Path.Combine(ScanDir(repo), f), File.ReadAllText(Path.Combine(ScanDir(repo), f)).Replace(placeholder, head, StringComparison.Ordinal));
                return clone;
            }
            string Read(string clone, string rel) => File.ReadAllText(Path.Combine(clone, rel));

            Case("one-rule-orphan-update (a site is an edit for no consumer without a verified checkout, and only when the verified checkout establishes it: bare apply lists it as advisory, update lists it as refused and writes nothing, plan and execution agree, and ua apply derives the same site from the same clone)", () =>
            {
                var bad = new List<string>();
                void Want(string what, string got, string want) { if (got != want) bad.Add($"{what}: [{got}] (want [{want}])"); }
                // the discrepancy as it was: an orphan Update (a project that never references the package) whose row a
                // lock file corroborates. `ua apply --repo` refused it; bare `ua apply` made it an edit, and
                // `ua update --apply` rewrote the line.
                string[] Consumer(string repo) => [Ref(repo, site, 6, widget, "1.0.0", legacy), Lock(repo, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), ProjectAt(repo, site), Targets(repo, site, "net8.0")];
                Scan("u-orphan", Consumer("u-orphan"));
                Scan("u-include", Consumer("u-include"));
                // a repository with more candidate sites than one packet line may hold (the contract caps a string at 1024 characters)
                var many = Enumerable.Range(0, 45).Select(i => Ref("u-many", site, 6 + i, widget, "1.0.0", legacy)).ToList();
                Scan("u-many", [.. many, Lock("u-many", "src/packages.lock.json", 60, widget, "1.0.0", "direct"), ProjectAt("u-many", site), Targets("u-many", site, "net8.0")]);
                string[] Orphan() => Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />");
                var include = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />");
                var cloneOrphan = Clone("u-orphan", (site, Orphan()));
                var cloneInclude = Clone("u-include", (site, include));
                var fixture = BindFixture("rule", "u-orphan", "u-include", "u-many");
                var cacheDir = Path.Combine(root, "compat-cache-rule"); Directory.CreateDirectory(cacheDir);
                Program.WriteArtifactFile(CompatCache.CachePath(cacheDir, widget), JsonSerializer.Serialize(new CompatCacheFile
                {
                    Id = widget, TotalVersionsAvailable = 2, AllVersionsSimple = ["2.0.0", "1.0.0"],
                    Versions = [new CompatVersion { Version = "2.0.0", TargetFrameworks = ["net8.0"], IsLatestForMajor = true }, new CompatVersion { Version = "1.0.0", TargetFrameworks = ["net8.0"], IsLatestForMajor = true }],
                }, new JsonSerializerOptions { WriteIndented = true }));
                var reposRoot = Path.Combine(root, "checkouts");
                (int, string?) UpdateOf(bool apply, string repo) => Upgrade.Update(new Upgrade.UpdateOptions(fixture, repo, reposRoot, cacheDir, null, null, apply, null, UpdateDotNet: false));
                string EditsOf(string text)
                {
                    var doc = JsonDocument.Parse(text).RootElement;
                    return string.Join(" ; ", doc.GetProperty("packages").EnumerateArray().SelectMany(p2 => p2.GetProperty("edits").EnumerateArray())
                        .Select(e => $"{e.GetProperty("path").GetString()}|{e.GetProperty("line").GetInt32()}|{e.GetProperty("attribute").GetString()}|{e.GetProperty("fromVersion").GetString()}->{e.GetProperty("toVersion").GetString()}|applied={e.TryGetProperty("applied", out var a) && a.GetBoolean()}"));
                }
                string NoteOf(string text) => string.Join(" | ", JsonDocument.Parse(text).RootElement.GetProperty("packages").EnumerateArray().Where(p2 => p2.GetProperty("packageName").GetString() == widget && p2.TryGetProperty("note", out _)).Select(p2 => p2.GetProperty("note").GetString() ?? ""));
                string RepoNote(JsonElement manifest, string repo) => string.Join(" | ", manifest.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Where(u => u.GetProperty("repo").GetString() == repo).Select(u => u.GetProperty("action").GetString() + ": " + (u.TryGetProperty("note", out var n) ? n.GetString() : "")));

                // ---- bare ua apply: every site of every repository is advisory, none is an edit ----
                var outBare = Path.Combine(root, "apply-rule", "bare");
                var (rcBare, errBare) = Captured(() => Apply.Run(fixture, null, outBare));
                if (rcBare != 0) bad.Add($"bare apply must still write its manifest (exit {rcBare}: {errBare.Trim()})");
                else
                {
                    var bare = JsonDocument.Parse(ApplyText(outBare)).RootElement;
                    var edits = bare.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).SelectMany(u => u.GetProperty("edits").EnumerateArray()).ToList();
                    if (edits.Count != 0) bad.Add($"bare apply must derive no edit without a checkout (got {edits.Count}: {string.Join(" ; ", edits.Select(e => e.ToString()))})");
                    var (orphan, includeUnit) = (RepoNote(bare, "u-orphan"), RepoNote(bare, "u-include"));
                    foreach (var (what, note) in new[] { ("the orphan Update's repository", orphan), ("the Include's repository", includeUnit) })
                    {
                        if (!note.StartsWith("no-edit-site: advisory — no verified checkout", StringComparison.Ordinal) || !note.Contains($"{site}:6 1.0.0", StringComparison.Ordinal) || !note.Contains("ua apply --repo", StringComparison.Ordinal))
                            bad.Add($"bare apply must name {what}'s site as advisory, with the way to verify it (got [{note}])");
                    }
                    if (bare.GetProperty("waves").EnumerateArray().SelectMany(w => w.GetProperty("units").EnumerateArray()).Any(u => u.GetProperty("action").GetString() == "edit")) bad.Add("no unit of a checkout-less manifest may be an edit");
                    if (!errBare.Contains("0 verified edit(s)", StringComparison.Ordinal)) bad.Add($"the summary line must count zero edits (got [{errBare.Trim()}])");
                }

                // ---- the task packet reads the same derivation: it names no checkout, so nothing in it is an edit —
                // every candidate site rides as advisory, with its reason, one line each where a unit has many ----
                {
                    var editWave = 0;
                    for (var w = 1; w <= 4 && editWave == 0; w++)
                    {
                        var (pkText, pkRc) = Packet.Run(fixture, w);
                        if (pkRc == 0 && (pkText ?? "").Contains("u-many: advisory", StringComparison.Ordinal)) editWave = w;
                    }
                    if (editWave == 0) bad.Add("no wave of the packet names the consumers' advisory sites");
                    else
                    {
                        var (packetOfWave, _) = Packet.Run(fixture, editWave);
                        var expected = JsonDocument.Parse(packetOfWave ?? "").RootElement.GetProperty("expectedEvidence").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                        if (expected.Any(x => x.Contains(" src/App.csproj " + widget + " ", StringComparison.Ordinal) && x.Contains("(E", StringComparison.Ordinal))) bad.Add($"a packet that names no checkout must list no edit: {string.Join(" | ", expected.Where(x => x.Contains("(E", StringComparison.Ordinal)))}");
                        foreach (var repo in new[] { "u-orphan", "u-include", "u-many" })
                            if (!expected.Any(x => x.StartsWith(repo + ": advisory — no verified checkout for " + repo + ", no edit is derived", StringComparison.Ordinal)))
                                bad.Add($"the packet must say that {repo}'s sites are advisory and why (got {string.Join(" | ", expected.Where(x => x.StartsWith(repo + ":", StringComparison.Ordinal)).Select(x => x[..Math.Min(90, x.Length)]))})");
                        var manySites = expected.Where(x => x.StartsWith("u-many: candidate site: ", StringComparison.Ordinal)).ToList();
                        if (manySites.Count != 45 || !manySites.Contains($"u-many: candidate site: {site}:6 1.0.0") || !manySites.Contains($"u-many: candidate site: {site}:50 1.0.0")) bad.Add($"every candidate site of a unit with many must reach the packet, one line each (got {manySites.Count})");
                        if (!expected.Any(x => x == $"u-include: advisory — no verified checkout for u-include, no edit is derived ({Apply.NoCheckoutGiven}) | candidate sites: {site}:6 1.0.0")) bad.Add($"a unit with few sites carries them on its advisory line (got {string.Join(" | ", expected.Where(x => x.StartsWith("u-include:", StringComparison.Ordinal)))})");
                        if (expected.Any(x => x.Length > 1024)) bad.Add("a packet line exceeds the contract's 1024 characters");
                    }
                }

                // ---- the orphan Update: refused by ua update's plan and by its execution alike, written by neither ----
                var (rcPlan, planText) = UpdateOf(apply: false, "u-orphan");
                if (rcPlan != 0 || planText is null) bad.Add($"the plan must be written (exit {rcPlan})");
                else
                {
                    Want("update, plan: the orphan Update", EditsOf(planText), "");
                    var planNote = NoteOf(planText);
                    if (!planNote.Contains("refused, not edited: ", StringComparison.Ordinal) || !planNote.Contains($"{site}:6 1.0.0", StringComparison.Ordinal) || !planNote.Contains("no declaration of the package is in effect where the Update at src/App.csproj:6 is evaluated", StringComparison.Ordinal)) bad.Add($"update must name the orphan Update as refused, with the site and the reason (got [{planNote}])");
                    if (planNote.Contains("advisory", StringComparison.Ordinal)) bad.Add("a verified checkout leaves nothing advisory");
                    var (rcApply, applyText) = UpdateOf(apply: true, "u-orphan");
                    if (rcApply != 0 || applyText is null) bad.Add($"execution must run to its report (exit {rcApply})");
                    else { Want("update, execution: the same decision", EditsOf(applyText), EditsOf(planText)); Want("update, execution: the same reason", NoteOf(applyText), planNote); }
                    if (Read(cloneOrphan, site) != string.Join("\n", Orphan()) + "\n") bad.Add("update --apply rewrote an orphan Update");
                }

                // ---- control: a real Include. ua apply and ua update derive the same site from the same clone ----
                var outApply = Path.Combine(root, "apply-rule", "include");
                var (rcA, errA) = Captured(() => Apply.Run(fixture, cloneInclude, outApply));
                if (rcA != 0) bad.Add($"apply must edit the Include's clone (exit {rcA}: {errA.Trim()})");
                else if (EditsIn(outApply) != $"{site}|6|1.0.0->2.0.0") bad.Add($"apply did not derive the Include's site alone (got [{EditsIn(outApply)}])");
                var (rcPlanI, planI) = UpdateOf(apply: false, "u-include");
                if (rcPlanI != 0 || planI is null) bad.Add($"the Include's plan must be written (exit {rcPlanI})");
                else
                {
                    Want("update, plan: the Include", EditsOf(planI), $"{site}|6|Version|1.0.0->2.0.0|applied=False");
                    var (rcApplyI, applyI) = UpdateOf(apply: true, "u-include");
                    if (rcApplyI != 0 || applyI is null) bad.Add($"execution must run to its report (exit {rcApplyI})");
                    else if (EditsOf(applyI) != $"{site}|6|Version|1.0.0->2.0.0|applied=True") bad.Add($"update --apply must write the Include's edit (got [{EditsOf(applyI ?? "")}])");
                    var after = Read(cloneInclude, site);
                    if (after != string.Join("\n", Csproj($"<PackageReference Include=\"{widget}\" Version=\"2.0.0\" />")) + "\n") bad.Add("update --apply wrote something other than the one edit");
                    // revalidated before writing: the clone is no longer the verified checkout, so nothing more is written
                    var (rcAgain, textAgain) = UpdateOf(apply: true, "u-include");
                    if (rcAgain != Apply.RefusalExit || textAgain is not null) bad.Add($"a checkout that changed since it was verified must refuse execution (got {rcAgain}: {(textAgain ?? "").Length} characters)");
                    if (Read(cloneInclude, site) != after) bad.Add("a second update --apply wrote again");
                    var (rcPlanAgain, planAgain) = UpdateOf(apply: false, "u-include");
                    if (rcPlanAgain != 0 || EditsOf(planAgain ?? "") != "") bad.Add($"the plan of a checkout that changed must derive no edit (got {rcPlanAgain}: [{(planAgain is null ? "" : EditsOf(planAgain))}])");
                }
                if (bad.Count > 0) throw new Exception($"{bad.Count} one-rule check(s) wrong: " + string.Join("; ", bad));
            });

            Case("one-rule-unverified-checkout (a checkout ua update cannot verify yields no edit: the plan is advisory and says why, execution refuses by name and writes nothing — a changed file, a moved revision, no checkout and an immutable snapshot alike; the sweep receipts each)", () =>
            {
                var bad = new List<string>();
                string[] Consumer(string repo) => [Ref(repo, site, 6, widget, "1.0.0", legacy), Lock(repo, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), ProjectAt(repo, site), Targets(repo, site, "net8.0")];
                Scan("u-changed", Consumer("u-changed"));
                Scan("u-moved", Consumer("u-moved"));
                Scan("u-absent", Consumer("u-absent"));
                Scan("u-snapshot", Consumer("u-snapshot"));
                var include = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />");
                var changed = Clone("u-changed", (site, include));
                var moved = Clone("u-moved", (site, include));
                var snapshotDir = Checkout("u-snapshot", (site, include)); // a plain directory with a snapshot descriptor at the evidence's revision
                var fixture = BindFixture("rule-unverified", "u-changed", "u-moved", "u-absent", "u-snapshot");
                var cacheDir = Path.Combine(root, "compat-cache-rule"); // written by the case above
                var reposRoot = Path.Combine(root, "checkouts");
                // the clone that changed: its project file differs from HEAD where an edit is decided
                File.AppendAllText(Path.Combine(changed, site), "<!-- local -->\n");
                // the clone that moved on: a new commit, so HEAD is no longer the revision the evidence names
                File.AppendAllText(Path.Combine(moved, "README.md"), "a note\n");
                Git(moved, [.. identity, "add", "-A"]); Git(moved, [.. identity, "commit", "-q", "-m", "moved"]);
                var before = new Dictionary<string, string> { ["u-changed"] = Read(changed, site), ["u-moved"] = Read(moved, site), ["u-snapshot"] = Read(snapshotDir, site) };
                int UpdateEdits(string text) => JsonDocument.Parse(text).RootElement.GetProperty("packages").EnumerateArray().Sum(p2 => p2.GetProperty("edits").GetArrayLength());
                string UpdateNote(string text) => string.Join(" | ", JsonDocument.Parse(text).RootElement.GetProperty("packages").EnumerateArray().Where(p2 => p2.TryGetProperty("note", out _)).Select(p2 => p2.GetProperty("note").GetString() ?? ""));
                // plan: written for every one; it derives an edit only from the snapshot (verified), and names the reason for the rest.
                // execution: refuses (6) with no report, naming the reason; nothing is written either way.
                foreach (var (repo, planEdits, reason) in new (string, int, string)[]
                {
                    ("u-changed", 0, "the working tree differs from HEAD where an edit is decided (src/App.csproj)"),
                    ("u-moved", 0, "the checkout is at"),
                    ("u-absent", 0, "no checkout under --repos-root"),
                    ("u-snapshot", 1, "the checkout is a verified snapshot — immutable"),
                })
                {
                    var (rcPlan, planText) = Upgrade.Update(new Upgrade.UpdateOptions(fixture, repo, reposRoot, cacheDir, null, null, false, null, UpdateDotNet: false));
                    if (rcPlan != 0 || planText is null) bad.Add($"[{repo}, plan] must be written (got {rcPlan})");
                    else
                    {
                        if (UpdateEdits(planText) != planEdits) bad.Add($"[{repo}, plan] must derive {planEdits} edit(s) (got {UpdateEdits(planText)})");
                        if (planText.Contains("\"applied\"", StringComparison.Ordinal)) bad.Add($"[{repo}, plan] a plan carries no applied edit");
                        if (planEdits == 0 && (!UpdateNote(planText).Contains(reason, StringComparison.Ordinal) || !UpdateNote(planText).Contains("advisory — no verified checkout", StringComparison.Ordinal)))
                            bad.Add($"[{repo}, plan] the note must say why no checkout was verified ([{reason}]) (got [{UpdateNote(planText)}])");
                    }
                    var (rcExec, execText) = (0, null as string);
                    var (_, errExec) = Captured(() => { (rcExec, execText) = Upgrade.Update(new Upgrade.UpdateOptions(fixture, repo, reposRoot, cacheDir, null, null, true, null, UpdateDotNet: false)); return rcExec; });
                    if (rcExec != Apply.RefusalExit || execText is not null) bad.Add($"[{repo}, execution] must refuse (6) with no report (got {rcExec}: {(execText ?? "").Length} characters)");
                    var line = planEdits == 1 ? "error: the checkout is a verified snapshot — immutable, and ua does not write into it" : "error: checkout not verified — ";
                    if (!errExec.Contains(line, StringComparison.Ordinal) || !errExec.Contains(reason, StringComparison.Ordinal)) bad.Add($"[{repo}, execution] the refusal must name the reason ([{line} … {reason}]) (got [{errExec.Trim()}])");
                    if (Directory.Exists(Path.Combine(reposRoot, repo)) && Read(Path.Combine(reposRoot, repo), site) != before[repo]) bad.Add($"[{repo}] something was written into the checkout");
                }
                // the sweep: a plan per repository, each advisory; in execution a receipt per repository, nothing applied
                var outAll = Path.Combine(root, "all-max-rule");
                var (rcAll, plannedAll, _, skippedAll) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(fixture, reposRoot, cacheDir, null, null, Apply: false, outAll));
                if (rcAll != 0 || plannedAll != 4) bad.Add($"the advisory sweep must write four plans (got {rcAll}: {plannedAll})");
                else if (new[] { "u-changed", "u-moved", "u-absent", "u-snapshot" }.Any(r => !File.Exists(Path.Combine(outAll, r + ".update-plan.json")) || File.ReadAllText(Path.Combine(outAll, r + ".update-plan.json")).Contains("\"applied\"", StringComparison.Ordinal)))
                    bad.Add("every advisory plan must be written, and none may carry an applied edit");
                var (rcAllApply, plannedApply, appliedAll, skippedApply) = Upgrade.UpdateAll(new Upgrade.UpdateAllOptions(fixture, reposRoot, cacheDir, null, null, Apply: true, outAll));
                if (rcAllApply != 0 || plannedApply != 0 || appliedAll != 0) bad.Add($"an execution against unverified checkouts must apply nothing (got {rcAllApply}: planned {plannedApply}, applied {appliedAll})");
                if (skippedApply.Count != 4 || skippedApply.Count(s2 => s2.Contains("checkout not verified — ", StringComparison.Ordinal) && s2.EndsWith("; nothing written)", StringComparison.Ordinal)) != 3 || !skippedApply.Any(s2 => s2.StartsWith("u-absent (no checkout under ", StringComparison.Ordinal)))
                    bad.Add($"every repository must get a receipt: why its checkout was not verified and that nothing was written, or that it has no checkout (got {string.Join(" | ", skippedApply)})");
                foreach (var (repo, text) in before) if (Read(Path.Combine(reposRoot, repo), site) != text) bad.Add($"[{repo}] the sweep wrote into the checkout");
                if (bad.Count > 0) throw new Exception($"{bad.Count} unverified-checkout check(s) wrong: " + string.Join("; ", bad));
            });

            Case("one-rule-lock-only (a repository whose scan holds only lock rows is a consumer, but nothing ua reads in it names a revision: its checkout is identified as that repository and still cannot be verified — the refusal says so, and not that the evidence does not know the repository; nothing is written)", () =>
            {
                var bad = new List<string>();
                // no reference row at all: the scan never saw where the package is declared — the lock file did
                Scan("u-lockonly", Lock("u-lockonly", "src/packages.lock.json", 5, widget, "1.0.0", "direct"), ProjectAt("u-lockonly", site), Targets("u-lockonly", site, "net8.0"));
                var clone = Clone("u-lockonly", (site, Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />")));
                var fixture = BindFixture("rule-lockonly", "u-lockonly");
                var outDir = Path.Combine(root, "apply-rule", "lockonly");
                var (rc, err) = Captured(() => Apply.Run(fixture, clone, outDir));
                if (rc != Apply.RefusalExit) bad.Add($"a checkout whose evidence names no revision must refuse (got {rc})");
                if (!err.Contains("checkout not verified — the evidence of u-lockonly names no revision: nothing in a checkout can be verified against it", StringComparison.Ordinal))
                    bad.Add($"the refusal must say the evidence names no revision — not that it does not know the repository (got [{err.Trim()}])");
                if (Directory.Exists(outDir)) bad.Add("a refusal wrote an output directory");
                if (Read(clone, site) != string.Join("\n", Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />")) + "\n") bad.Add("something was written into the checkout");
                if (bad.Count > 0) throw new Exception($"{bad.Count} lock-only check(s) wrong: " + string.Join("; ", bad));
            });

            Case("one-rule-push (ua push derives edits only from a tree bound to the evidence: with no checkout nothing is an edit; dry-run and execution read the base commit through the same reader and derive the same edits; a base at another revision, an origin naming another repository or an unestablished site refuse and leave no branch)", () =>
            {
                var bad = new List<string>();
                string[] Consumer(string repo) => [Ref(repo, site, 6, widget, "1.0.0", legacy), Lock(repo, "src/packages.lock.json", 5, widget, "1.0.0", "direct"), ProjectAt(repo, site), Targets(repo, site, "net8.0")];
                Scan("p-include", Consumer("p-include"));
                Scan("p-orphan", Consumer("p-orphan"));
                Scan("p-drift", Consumer("p-drift"));
                var include = Csproj($"<PackageReference Include=\"{widget}\" Version=\"1.0.0\" />");
                var clone = Clone("p-include", (site, include));
                var cloneOrphan = Clone("p-orphan", (site, Csproj($"<PackageReference Update=\"{widget}\" Version=\"1.0.0\" />")));
                // a repository whose base branch moved past the revision its evidence names
                var cloneDrift = Clone("p-drift", (site, include));
                File.AppendAllText(Path.Combine(cloneDrift, "README.md"), "a note\n");
                Git(cloneDrift, [.. identity, "add", "-A"]); Git(cloneDrift, [.. identity, "commit", "-q", "-m", "drift"]);
                var fixtureOf = (string name) => BindFixture("rule-push-" + name, "p-" + name);
                string Branches(string dir) => Git(dir, "for-each-ref", "--format=%(refname:short)", "refs/heads/ua").Trim();
                string ReportEdits(string dir) => File.Exists(Path.Combine(dir, "push.v1.json"))
                    ? string.Join(" ; ", JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "push.v1.json"))).RootElement.GetProperty("waves").EnumerateArray().Select(w => $"wave {w.GetProperty("index").GetInt32()}: {w.GetProperty("edits").GetInt32()} edit(s)")) : "(no report)";
                string Observations(string dir) => File.Exists(Path.Combine(dir, "push.v1.json"))
                    ? string.Join(" | ", JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "push.v1.json"))).RootElement.GetProperty("observed").EnumerateArray().Select(o2 => o2.TryGetProperty("failure", out var f2) ? f2.GetString() ?? "" : "")) : "";
                var fixture = fixtureOf("include");

                // ---- no checkout: the report is advisory — no edit, every candidate site named, nothing asked of git ----
                var outNone = Path.Combine(root, "push-rule", "none");
                var (rcNone, errNone) = Captured(() => Push.Run(fixture, null, null, outNone, true, false));
                if (rcNone != 0) bad.Add($"a checkout-less dry-run must still write its report (exit {rcNone}: {errNone.Trim()})");
                else if (ReportEdits(outNone).Contains("1 edit") || !ReportEdits(outNone).Contains("0 edit")) bad.Add($"a checkout-less dry-run must derive no edit (got [{ReportEdits(outNone)}])");
                else if (!Observations(outNone).Contains("advisory (no checkout was given)", StringComparison.Ordinal) || !Observations(outNone).Contains($"{site}:6 1.0.0", StringComparison.Ordinal)) bad.Add($"the report must say it is advisory and name the candidate sites (got [{Observations(outNone)}])");

                // ---- the base commit bound: dry-run and execution derive the same edits; execution commits exactly those ----
                var outDry = Path.Combine(root, "push-rule", "dry");
                var (rcDry, errDry) = Captured(() => Push.Run(fixture, clone, "main", outDry, true, false));
                if (rcDry != 0) bad.Add($"the dry-run must succeed against a clone at the evidence's revision (exit {rcDry}: {errDry.Trim()})");
                else if (!ReportEdits(outDry).Contains("1 edit")) bad.Add($"the dry-run must derive the Include's edit (got [{ReportEdits(outDry)}])");
                if (Branches(clone).Length > 0) bad.Add("a dry-run created a branch");
                var outLocal = Path.Combine(root, "push-rule", "local");
                var (rcLocal, errLocal) = Captured(() => Push.Run(fixture, clone, "main", outLocal, false, false));
                if (rcLocal != 0) bad.Add($"execution must succeed (exit {rcLocal}: {errLocal.Trim()})");
                else
                {
                    if (ReportEdits(outLocal) != ReportEdits(outDry)) bad.Add($"dry-run and execution must derive the same edits ([{ReportEdits(outDry)}] vs [{ReportEdits(outLocal)}])");
                    var editWaves = JsonDocument.Parse(File.ReadAllText(Path.Combine(outLocal, "push.v1.json"))).RootElement.GetProperty("waves").EnumerateArray().Where(w2 => w2.GetProperty("edits").GetInt32() > 0).ToList();
                    var branch = editWaves.Count == 1 ? editWaves[0].GetProperty("branch").GetString() ?? "" : "";
                    if (!branch.StartsWith("ua/wave-", StringComparison.Ordinal)) bad.Add($"exactly one wave must carry the edit, and the report must name its branch (got {editWaves.Count} wave(s) with edits)");
                    // git's answers are evidence, never an exception: a probe that fails says so in the failure list
                    string Probe(string dir, params string[] args)
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("git", new[] { "-C", dir }.Concat(args)) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                        using var p = System.Diagnostics.Process.Start(psi)!;
                        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd(); p.WaitForExit();
                        return p.ExitCode == 0 ? o : $"(git {string.Join(' ', args)} exited {p.ExitCode}: {e.Trim()})";
                    }
                    var committed = Probe(clone, "show", $"{branch}:{site}");
                    if (committed.Trim() != string.Join("\n", Csproj($"<PackageReference Include=\"{widget}\" Version=\"2.0.0\" />")).Trim()) bad.Add($"the committed tree does not carry exactly the derived edit (got [{committed.Trim()}]; stderr of the run: [{errLocal.Trim()}]; refs [{Branches(clone)}])");
                    if (Probe(clone, "rev-list", "--count", $"main..{branch}").Trim() != "1") bad.Add($"the wave must be one commit on top of the base (got [{Probe(clone, "rev-list", "--count", $"main..{branch}").Trim()}])");
                    if (Read(clone, site) != string.Join("\n", include) + "\n" || Probe(clone, "rev-parse", "--abbrev-ref", "HEAD").Trim() != "main") bad.Add("the operator's own checkout must be left as it was");
                    var (rcAgain, _) = Captured(() => Push.Run(fixture, clone, "main", outLocal, false, false));
                    if (rcAgain != Push.RefusalExit) bad.Add($"a re-run must refuse on the existing branch (got {rcAgain})");
                }

                // ---- a base at another revision, and an origin naming another repository: refused before any edit, nothing created ----
                foreach (var (what, fx, dir, reason) in new (string, string, string, string)[]
                {
                    ("a base past the evidence's revision", fixtureOf("drift"), cloneDrift, "'main' is at"),
                    ("an origin naming another repository", fixtureOf("include"), cloneOrphan, "no repository in the evidence is the one"),
                })
                {
                    var outR = Path.Combine(root, "push-rule", "refused-" + Path.GetFileName(dir));
                    var (rcR, errR) = Captured(() => Push.Run(fx, dir, "main", outR, false, false));
                    if (rcR != Apply.RefusalExit || !errR.Contains("checkout not verified", StringComparison.Ordinal) || !errR.Contains(reason, StringComparison.Ordinal)) bad.Add($"[{what}] must refuse (6) by name (got {rcR}: [{errR.Trim()}])");
                    if (Branches(dir).Length > 0) bad.Add($"[{what}] created a branch");
                }
                // ---- a site the bound tree does not establish: the orphan Update is no edit here either ----
                var orphanFixture = fixtureOf("orphan");
                var outOrphan = Path.Combine(root, "push-rule", "orphan");
                var (rcOrphan, errOrphan) = Captured(() => Push.Run(orphanFixture, cloneOrphan, "main", outOrphan, false, false));
                if (rcOrphan != 0) bad.Add($"a wave with no edit commits nothing and succeeds (exit {rcOrphan}: {errOrphan.Trim()})");
                else if (ReportEdits(outOrphan).Contains("1 edit") || Branches(cloneOrphan).Length > 0) bad.Add($"an orphan Update must be no edit for push (got [{ReportEdits(outOrphan)}]; branches [{Branches(cloneOrphan)}])");
                if (bad.Count > 0) throw new Exception($"{bad.Count} push check(s) wrong: " + string.Join("; ", bad));
            });
        }

    }

    // ---- checkout binding and the one reader (docs/contracts/ua-dependency-graph-v0.md §24) ----
    // Every case drives the boundary with fakes that count: a refused path must cost nothing — no probe,
    // no read — and a file that is missing, refused or unverified never comes back as text.
    sealed class CountingFiles : ICheckoutFiles
    {
        readonly RealCheckoutFiles real = new();
        public readonly List<string> Calls = new();
        public void Clear() => Calls.Clear();
        public int ContentCalls => Calls.Count(c => c.StartsWith("exists:", StringComparison.Ordinal) || c.StartsWith("read:", StringComparison.Ordinal));
        public bool DirectoryExists(string p) { Calls.Add("dir:" + p); return real.DirectoryExists(p); }
        public bool FileExists(string p) { Calls.Add("exists:" + p); return real.FileExists(p); }
        public byte[]? ReadAllBytes(string p) { Calls.Add("read:" + p); return real.ReadAllBytes(p); }
        public IEnumerable<string> ProjectFiles(string p) { Calls.Add("list:" + p); return real.ProjectFiles(p); }
        public void WriteAllText(string p, string text) { Calls.Add("write:" + p); real.WriteAllText(p, text); }
        public readonly Dictionary<string, string> Links = new(Fs.Identity);
        public bool SyntheticLinksOnly;
        public string? LinkTarget(string p) { Calls.Add("link:" + p); return Links.TryGetValue(p, out var link) ? link : SyntheticLinksOnly ? null : real.LinkTarget(p); }
    }

    // a git that answers from a script and remembers what it was asked
    internal sealed class ScriptedGit : IGitProbe
    {
        public readonly Dictionary<string, (int Rc, string Out)> Answers = new(StringComparer.Ordinal);
        public readonly List<string> Asked = new();
        internal static string K(params string[] args) => string.Join("\u0001", args);
        public (int Rc, string Out) Run(string dir, params string[] args)
        {
            var key = K(args);
            Asked.Add(key);
            return Answers.TryGetValue(key, out var answer) ? answer : (128, "");
        }
    }

    static void CheckoutBoundarySelfTest(Action<string> ok, Action<string> fail)
    {
        void Case(string name, Action body)
        {
            try { body(); ok(name); }
            catch (Exception ex) { fail($"{name}: {ex.Message}"); }
        }
        var root = Path.Combine(Path.GetTempPath(), "ua-bound-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            const string marker = "ZZ-OUTSIDE-MARKER-7f3a";
            const string sha = "1111111111111111111111111111111111111111", other = "2222222222222222222222222222222222222222";
            var checkout = Path.Combine(root, "repo");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(Path.Combine(checkout, "src")); Directory.CreateDirectory(outside);
            var project = "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"Example.Widget\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n";
            File.WriteAllText(Path.Combine(checkout, "src", "App.csproj"), project);
            File.WriteAllText(Path.Combine(outside, "App.csproj"), $"<Project>{marker}</Project>\n");
            var appFull = Path.Combine(checkout, "src", "App.csproj");
            string Why(string? w) => w ?? "";

            Case("checkout-reader-refuses (a path from evidence that is not a normalized repository-relative path inside the checkout is refused with a reason, and costs no filesystem call at all)", () =>
            {
                var files = new CountingFiles();
                var reader = BoundCheckout.Contained(checkout, files);
                var bad = new List<string>();
                void Denied(string path, string shown)
                {
                    files.Clear();
                    var (absolute, why) = reader.Resolve(path);
                    var text = reader.Read(path);
                    var lines = reader.Lines(path);
                    if (absolute is not null || text.Read || text.Text is not null || lines.Length != 0) bad.Add($"[{shown}] came back resolved or as text");
                    if (string.IsNullOrWhiteSpace(why) || string.IsNullOrWhiteSpace(Why(text.Why))) bad.Add($"[{shown}] refused without a reason");
                    if (files.Calls.Count != 0) bad.Add($"[{shown}] cost {files.Calls.Count} filesystem call(s): {string.Join(" | ", files.Calls)}");
                    if ((Why(why) + Why(text.Why)).Contains(marker, StringComparison.Ordinal)) bad.Add($"[{shown}] returned text from outside the checkout");
                }
                foreach (var (path, shown) in new (string, string)[]
                {
                    ("../outside/App.csproj", "../outside/App.csproj"), ("..", ".."), (".", "."), ("", "empty"), ("   ", "blank"),
                    ("/etc/hosts", "/etc/hosts"), (outside, "an absolute path"), (Path.Combine(outside, "App.csproj"), "an absolute file"),
                    ("src/../../outside/App.csproj", "src/../../outside"), ("src\\..\\..\\outside\\App.csproj", "backslash parent"),
                    ("C:/x.csproj", "C:/x.csproj"), ("C:\\x.csproj", "C:\\x.csproj"), ("\\\\server\\share\\x.csproj", "\\\\server\\share"), ("//server/share/x.csproj", "//server/share"),
                    ("src/./App.csproj", "src/./App.csproj"), ("src/App.csproj.", "trailing dot"), ("src/App.csproj ", "trailing space"), ("src /App.csproj", "space inside"),
                    ("src/App.csproj\n", "newline"), ("src/App.csproj\r\n", "crlf"), ("src/App\u0000.csproj", "nul"), ("src/\u0085App.csproj", "C1 control"),
                    ("file:stream", "a stream"), ("http://x/y.csproj", "a URL"), ("/", "root"), ("////", "slashes"),
                }) Denied(path, shown);
                if (OperatingSystem.IsWindows()) Denied("src/App.csproj:stream", "an alternate data stream");
                if (bad.Count > 0) throw new Exception($"{bad.Count} refused-path check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-reader-controls (an in-bound path reads with its own text, once; an alias of the same file is the same file; a missing file or a directory is not a read)", () =>
            {
                var files = new CountingFiles();
                var reader = BoundCheckout.Contained(checkout, files);
                var bad = new List<string>();
                var text = reader.Read("src/App.csproj");
                if (!text.Read || text.Text != project || text.Why is not null) bad.Add("the project file did not read with its own text");
                if (text.Lines.Length != 5 || text.Lines[2].Contains("Example.Widget", StringComparison.Ordinal) != true) bad.Add("the lines of the file are not its lines");
                var reads = files.ContentCalls;
                var again = reader.Read("src/App.csproj");
                if (!again.Read || files.ContentCalls != reads) bad.Add("a second read of one file must cost nothing");
                if (reader.Read((string?)null).Read) bad.Add("a null path read");
                if (reader.Read("src/App.csproj/").Text != project) bad.Add("a trailing separator is the same file and must read it");
                var (absolute, why) = reader.Resolve("src/App.csproj");
                if (absolute is null || why is not null || !reader.Holds(absolute!)) bad.Add("an in-bound path did not resolve inside the checkout");
                if (!Fs.Identity.Equals(reader.Relative(absolute!), "src/App.csproj")) bad.Add("the relative path is not the evidence's");
                files.Clear();
                var missing = reader.Read("src/Missing.csproj");
                if (missing.Read || missing.Text is not null || missing.Why != SiteText.Missing || missing.Lines.Length != 0) bad.Add($"a missing file is anything but a missing file ({missing.Why})");
                var directory = reader.Read("src");
                if (directory.Read || directory.Why != SiteText.Missing) bad.Add($"a directory read as a file ({directory.Why})");
                if (files.Calls.Any(c => c.StartsWith("read:", StringComparison.Ordinal))) bad.Add("a missing file or a directory was read");
                // a case-variant spelling is the same file exactly where the filesystem says so
                var alias = reader.Read("SRC/APP.CSPROJ");
                if (Fs.Identity == StringComparer.OrdinalIgnoreCase) { if (!alias.Read || alias.Text != project) bad.Add("on a case-insensitive filesystem the upper-case spelling is the same file"); }
                else if (alias.Read) bad.Add("on a case-sensitive filesystem the upper-case spelling is another file");
                var under = reader.ProjectFilesUnder("src");
                if (under.Count != 1 || under[0].Relative != "src/App.csproj") bad.Add($"the project files below src are not src/App.csproj alone ({string.Join(", ", under.Select(u => u.Relative ?? u.Why))})");
                var refusedDir = reader.ProjectFilesUnder("../outside");
                if (refusedDir.Count != 1 || refusedDir[0].Relative is not null || string.IsNullOrWhiteSpace(refusedDir[0].Why)) bad.Add("a directory outside the checkout listed project files");
                if (bad.Count > 0) throw new Exception($"{bad.Count} control check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-reader-links (a link that leads outside the checkout — a directory, a file, or a chain through one inside it — is refused before anything beyond it is probed; a link that stays inside is the file it names)", () =>
            {
                var bad = new List<string>();
                try
                {
                    Directory.CreateSymbolicLink(Path.Combine(checkout, "link-out"), outside);
                    File.CreateSymbolicLink(Path.Combine(checkout, "src", "link-file.csproj"), Path.Combine(outside, "App.csproj"));
                    File.CreateSymbolicLink(Path.Combine(checkout, "src", "alias.csproj"), "App.csproj");
                    Directory.CreateSymbolicLink(Path.Combine(checkout, "src", "chain"), Path.Combine(checkout, "link-out"));
                    File.CreateSymbolicLink(Path.Combine(checkout, "src", "via-parent.csproj"), Path.Combine(checkout, "link-out", "App.csproj"));
                    File.CreateSymbolicLink(Path.Combine(checkout, "src", "parent-step.csproj"), "../link-out/../outside/App.csproj");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    Console.WriteLine($"note: checkout-reader-links skipped on this platform ({ex.GetType().Name}) — symlink creation unavailable");
                    return;
                }
                var files = new CountingFiles();
                var reader = BoundCheckout.Contained(checkout, files);
                void Escapes(string path)
                {
                    files.Clear();
                    var (absolute, why) = reader.Resolve(path);
                    var text = reader.Read(path);
                    if (absolute is not null || text.Read || text.Text is not null) bad.Add($"[{path}] came back resolved or as text");
                    if (Why(why) != "the path resolves outside the checkout" || Why(text.Why) != "the path resolves outside the checkout") bad.Add($"[{path}] refused for another reason ({why} / {text.Why})");
                    if (files.ContentCalls != 0) bad.Add($"[{path}] was probed or read beyond the link: {string.Join(" | ", files.Calls)}");
                    if (files.Calls.Any(c => !c.StartsWith("link:", StringComparison.Ordinal) || !c.StartsWith("link:" + reader.Root + Path.DirectorySeparatorChar, Fs.TextCompare)))
                        bad.Add($"[{path}] something was probed that is not a path component inside the checkout: {string.Join(" | ", files.Calls)}");
                }
                Escapes("link-out/App.csproj");
                Escapes("link-out");
                Escapes("src/link-file.csproj");
                Escapes("src/chain/App.csproj");
                Escapes("src/via-parent.csproj");
                Escapes("src/parent-step.csproj");
                Escapes("link-out/deeper/still/App.csproj");
                var alias = reader.Read("src/alias.csproj");
                if (!alias.Read || alias.Text != project) bad.Add("a link to a file inside the checkout did not read that file");
                var listed = reader.ProjectFilesUnder("src").Select(u => u.Relative).ToList();
                if (!listed.SequenceEqual(new[] { "src/App.csproj" })) bad.Add($"the listing followed or listed a link ({string.Join(", ", listed)})");
                if (bad.Count > 0) throw new Exception($"{bad.Count} link check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-root-walk (resolve each component before its parent step; stop cycles)", () =>
            {
                var files = new CountingFiles();
                var home = BoundCheckout.Canonicalize(root, files)!;
                string P(string name) => Path.Combine(home, name);
                files.Links[P("first")] = "second";
                files.Links[P("second")] = Path.Combine(checkout, "src");
                files.Links[P("redirect")] = Path.Combine("first", "..");
                files.Links[P("cycle")] = "cycle";
                for (int i = 0; i < 41; i++) files.Links[P("hop" + i)] = "hop" + (i + 1);
                if (!Fs.Identity.Equals(BoundCheckout.Canonicalize(P("hop1"), files), P("hop41"))
                    || BoundCheckout.Canonicalize(P("hop0"), files) is not null) throw new Exception("wrong root link limit");
                if (BoundCheckout.Canonicalize(P("cycle"), files) is not null) throw new Exception("cycle accepted");
                if (!Fs.Identity.Equals(BoundCheckout.Canonicalize(P("redirect"), files), P("repo")))
                    throw new Exception("parent step collapsed before resolving the link");
                files.Links[Path.Combine(home, "repo", "src", "parent")] = Path.Combine("..", "src", "App.csproj");
                files.Links[Path.Combine(home, "repo", "src", "dangling")] = "missing";
                if (BoundCheckout.Contained(checkout, files).Read("src/dangling").Read)
                    throw new Exception("dangling link was readable");
                if (BoundCheckout.Contained(checkout, files).Read("src/parent").Read)
                    throw new Exception("parent step below the boundary must refuse even when in bounds");
            });

            Case("checkout-volume-shapes (Windows parsed prefixes, independent of host OS)", () =>
            {
                // For \\srv\\share the runtime stops BEFORE the second separator: the share is empty.
                foreach (var invalid in new[] { @"\", @"\\", @"\\srv", @"\\srv\", @"\\\srv", @"\\srv\..",
                    @"\\srv\.", @"\\srv\ ", @"\\?\", @"\\.\", @"\??\", @"\\?\UNC\srv\", @"\\?\C:", @"C:", @"\\?\UNC\" })
                    if (BoundCheckout.CompleteWindowsVolume(invalid)) throw new Exception("accepted " + invalid);
                foreach (var valid in new[] { @"C:\", @"\\srv\share", @"\\srv\C$", @"\\?\C:\", @"\\.\C:\", @"\??\C:\",
                    @"\\?\UNC\srv\share", @"\\.\UNC\srv\share", @"\??\UNC\srv\share",
                    @"\\?\Volume{00000000-0000-0000-0000-000000000001}\" })
                    if (!BoundCheckout.CompleteWindowsVolume(valid)) throw new Exception("refused " + valid);
            });

            Case("checkout-volume-guid (a parsed GUID must preserve its exact braced spelling except case)", () =>
            {
                const string id = "{00000000-0000-0000-0000-000000000001}";
                foreach (var prefix in new[] { @"\\?\", @"\\.\", @"\??\" })
                {
                    bool Accept(string token) => BoundCheckout.CompleteWindowsVolume(prefix + "Volume" + token + "\\");
                    if (!Accept(id) || !Accept("{aBcDeF01-2345-6789-AbCd-0123456789aB}"))
                        throw new Exception("valid GUID refused for " + prefix);
                    // TryParseExact alone trims whitespace. Never repair the volume name.
                    foreach (var token in new[] { " " + id + " ", " " + id, id + "\t", "\u00A0" + id, id[1..^1],
                        "{+0000001-0000-0000-0000-000000000001}", "{0000000 -0000-0000-0000-000000000001}" })
                        if (Accept(token)) throw new Exception("accepted " + prefix + JsonSerializer.Serialize(token));
                }
            });
            Case("checkout-volume-share (reject control characters and embedded separators in either name)", () =>
            {
                foreach (var prefix in new[] { @"\\", @"\\?\UNC\", @"\\.\UNC\", @"\??\UNC\" })
                {
                    bool Accept(string pair) => BoundCheckout.CompleteWindowsVolume(prefix + pair);
                    if (!Accept(@"srv\C$") || !Accept(@"srv\shared files"))
                        throw new Exception("valid share refused for " + prefix);
                    foreach (var c in Enumerable.Range(0, 32).Select(i => (char)i).Append('/').Append('\\'))
                        if (Accept($"srv\\sh{c}are") || Accept($"s{c}rv\\share"))
                            throw new Exception($"accepted U+{(int)c:X4} for {prefix}");
                }
            });

            if (OperatingSystem.IsWindows())
                Case("checkout-root-volume (preserve the drive, never reinterpret a malformed share)", () =>
                {
                    var files = new CountingFiles { SyntheticLinksOnly = true };
                    const string alias = @"C:\a\link";
                    foreach (var (target, expected) in new (string, string?)[]
                    {
                        (@"\\\srv\share\repo", null), ("///srv/share/repo", null), (@"\\srv\\share\repo", null),
                        (@"\\srv\share\repo", @"\\srv\share\repo"), (@"C:repo", null),
                        (@"\work\repo", @"C:\work\repo"), ("/work/repo", @"C:\work\repo"),
                        (@"\\srv\share\\repo", @"\\srv\share\repo"), (@"\\srv/share\repo", @"\\srv\share\repo"),
                        (@"\\?\C:\repo", @"\\?\C:\repo"), (@"\\.\C:\repo", @"\\.\C:\repo"),
                        (@"\??\C:\repo", @"\??\C:\repo"), (@"\\?\UNC\srv\share\repo", @"\\?\UNC\srv\share\repo"),
                        (@"..\work\repo", @"C:\work\repo"), (@"C:\work\repo", @"C:\work\repo")
                    })
                    {
                        files.Links[alias] = target;
                        if (BoundCheckout.Canonicalize("C:/a/link", files) != expected)
                            throw new Exception("wrong root for " + target);
                    }
                    foreach (var malformed in new[] { @"\\", "//", @"\\srv", @"\\srv\", @"\\srv\\share\repo",
                        @"\?\..\work\repo", "/?/../work/repo", @"\\?\UNC\srv\\share", @"\\?\UNC\srv" })
                    {
                        files.Links[alias] = malformed;
                        foreach (var input in new[] { malformed, alias, alias + @"\srv\share\repo" })
                            if (BoundCheckout.Canonicalize(input, files) is not null)
                                throw new Exception("suffix supplied a volume for " + malformed);
                    }
                    const string guid = "{00000000-0000-0000-0000-000000000001}";
                    foreach (var prefix in new[] { @"\\?\", @"\\.\", @"\??\" })
                    {
                        var volume = prefix + "Volume" + guid;
                        files.Links[alias] = volume + @"\repo";
                        if (BoundCheckout.Canonicalize(alias, files) != volume + @"\repo") throw new Exception("valid GUID target refused");
                        files.Links[alias] = volume;
                        if (BoundCheckout.Canonicalize(alias + @"\repo", files) is not null) throw new Exception("suffix completed a GUID");
                    }
                    foreach (var target in new[] { @"\\?\Volume " + guid + @" \repo", @"\\srv\sh" + "\t" + @"are\repo",
                        "/??/C:/repo", @"\??\..\work", @"\\?\unc\srv\share", @"\\.\pipe\foo", @"\\?\GLOBALROOT\Device\x" })
                    {
                        files.Links[alias] = target;
                        if (BoundCheckout.Canonicalize(alias, files) is not null) throw new Exception("accepted malformed or unsupported root");
                    }
                    foreach (var volume in new[] { @"\\?\C:\", @"\\?\UNC\srv\share\", @"\\?\Volume" + guid + "\\" })
                    {
                        files.Links[volume + "link"] = @"\work";
                        if (BoundCheckout.Canonicalize(volume + "link", files) != volume + "work")
                            throw new Exception("lost device volume on relative link");
                    }
                    files.Links[alias] = @"D:\node";
                    files.Links[@"D:\node"] = @"\work";
                    files.Links[@"\\srv\share\a"] = @"\work";
                    if (BoundCheckout.Canonicalize(alias, files) != @"D:\work"
                        || BoundCheckout.Canonicalize(@"\\srv\share\a", files) != @"\\srv\share\work")
                        throw new Exception("volume-relative target did not inherit the current volume");
                });

            // ---- binding, with a scripted git and a counting filesystem ----
            var canonical = BoundCheckout.Canonicalize(checkout, new RealCheckoutFiles())!;
            var head = ScriptedGit.K("rev-parse", "HEAD"); var top = ScriptedGit.K("rev-parse", "--show-toplevel"); var origin = ScriptedGit.K("remote", "get-url", "origin");
            var status = ScriptedGit.K("status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
            var tracked = ScriptedGit.K("ls-files", "--error-unmatch", "--", ":(top,literal)src/App.csproj");
            var diff = ScriptedGit.K("diff", "--quiet", "HEAD", "--", ":(top,literal)src/App.csproj");
            (string? Revision, string Why) RevisionOf(string repo) => repo == "org/repo" ? (sha, "") : (null, $"the evidence of {repo} names no revision: nothing in a checkout can be verified against it");
            string? OriginOf(string o) => o.Contains("org/repo.git", StringComparison.Ordinal) ? "org/repo" : null;
            ScriptedGit Happy()
            {
                var git = new ScriptedGit();
                git.Answers[head] = (0, sha + "\n"); git.Answers[top] = (0, checkout + "\n"); git.Answers[origin] = (0, "git@example.invalid:org/repo.git\n");
                git.Answers[status] = (0, "!! obj/\0"); git.Answers[tracked] = (0, "src/App.csproj\n"); git.Answers[diff] = (0, "");
                return git;
            }
            Case("checkout-root-probes (both Git roots must resolve; no lexical fallback)", () =>
            {
                var files = new CountingFiles();
                var home = Path.GetDirectoryName(canonical)!;
                var alias = Path.Combine(home, "fake-alias");
                Directory.CreateDirectory(alias);
                files.Links[alias] = "fake-hop";
                var hop = Path.Combine(home, "fake-hop");
                files.Links[hop] = canonical;
                void Expect(string dir, string reported, bool accepts)
                {
                    var git = Happy();
                    git.Answers[top] = (0, reported);
                    git.Answers[ScriptedGit.K("rev-parse", "--verify", "--end-of-options", "main^{commit}")] = (0, sha);
                    var tree = CheckoutBinding.Bind(dir, OriginOf, _ => null, RevisionOf, git, files);
                    var commit = CheckoutBinding.BindCommit(dir, "main", OriginOf, RevisionOf, git, files);
                    if ((tree.Checkout is not null) != accepts || (commit.Checkout is not null) != accepts)
                        throw new Exception($"wrong Git binding for {dir} and {reported}");
                }
                Expect(alias, canonical, true);
                Expect(canonical, alias, true);
                files.Links[hop] = alias;
                Expect(alias, alias, false);
                Expect(canonical, alias, false);
                try { BoundCheckout.Contained(alias, files); throw new Exception("cycle accepted by containment helper"); }
                catch (InvalidOperationException) { }
            });
            Case("checkout-root-aliases (Git accepts a chain; a snapshot below Git never binds by alias)", () =>
            {
                var container = Path.Combine(root, "container");
                var nested = Path.Combine(container, "nested");
                Directory.CreateDirectory(nested);
                Directory.CreateDirectory(Path.Combine(container, ".git"));
                CheckoutBinding.WriteSnapshotDescriptor(nested, "org/repo", sha);
                var single = Path.Combine(root, "single");
                var twice = Path.Combine(root, "twice");
                var alias = Path.Combine(root, "alias");
                var chained = Path.Combine(root, "chained");
                var linkedParent = Path.Combine(root, "linked-parent");
                try
                {
                    Directory.CreateSymbolicLink(single, checkout);
                    Directory.CreateSymbolicLink(twice, "single");
                    Directory.CreateSymbolicLink(alias, nested);
                    Directory.CreateSymbolicLink(chained, "alias");
                    Directory.CreateSymbolicLink(linkedParent, container);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                { Console.WriteLine($"note: root aliases skipped ({ex.GetType().Name})"); return; }
                var bad = new List<string>();
                foreach (var path in new[] { checkout, single, twice })
                {
                    var git = Happy();
                    git.Answers[ScriptedGit.K("rev-parse", "--verify", "--end-of-options", "main^{commit}")] = (0, sha);
                    if (CheckoutBinding.Bind(path, OriginOf, _ => null, RevisionOf, git).Checkout?.Root != canonical)
                        bad.Add("checkout " + Path.GetFileName(path));
                    if (CheckoutBinding.BindCommit(path, "main", OriginOf, RevisionOf, git).Checkout?.Root != canonical)
                        bad.Add("commit " + Path.GetFileName(path));
                }
                foreach (var path in new[] { nested, alias, chained, Path.Combine(linkedParent, "nested") })
                {
                    var files = new CountingFiles();
                    var result = CheckoutBinding.Bind(path, OriginOf, n => n, RevisionOf, new ScriptedGit(), files);
                    if (result.Checkout is not null || !Why(result.Why).Contains("not a standalone tree", StringComparison.Ordinal)
                        || files.Calls.Any(c => c.StartsWith("read:", StringComparison.Ordinal)))
                        bad.Add("nested " + Path.GetFileName(path));
                }
                if (bad.Count > 0) throw new Exception(string.Join("; ", bad));
            });
            (BoundCheckout? Checkout, string? Why) BindWith(ScriptedGit git, CountingFiles files) => CheckoutBinding.Bind(checkout, OriginOf, _ => null, RevisionOf, git, files);
            void Refused(BoundCheckout? bound, string? why, CountingFiles files, string text)
            {
                var wrong = new List<string>();
                if (bound is not null) wrong.Add("a checkout that cannot be bound came back bound");
                if (string.IsNullOrWhiteSpace(why) || !Why(why).Contains(text, StringComparison.Ordinal)) wrong.Add($"the reason must name [{text}] (got [{Why(why)}])");
                if (files.Calls.Any(c => c.StartsWith("read:", StringComparison.Ordinal))) wrong.Add($"content was read before the checkout was bound: {string.Join(" | ", files.Calls)}");
                if (wrong.Count > 0) throw new Exception(string.Join("; ", wrong));
            }

            Case("checkout-bind-git (a git checkout binds to the one evidence repository its origin names when HEAD is the evidence's revision and nothing an edit is decided from differs from HEAD; otherwise it is refused by name and nothing in it is read)", () =>
            {
                var files = new CountingFiles();
                var bound = BindWith(Happy(), files);
                if (bound.Checkout is null) throw new Exception("a clean checkout at the evidence's revision did not bind: " + bound.Why);
                var c = bound.Checkout;
                if (!c.Verified || c.Repo != "org/repo" || c.Revision != sha || !c.How.StartsWith("git HEAD 111111111111", StringComparison.Ordinal) || c.Root != canonical) throw new Exception($"bound wrongly: {c.How} {c.Repo} {c.Revision} {c.Root}");
                // irrelevant local changes are not an edit's business
                foreach (var noise in new[] { " M README.md\0", "M  docs/guide.md\0", "?? notes.txt\0", "!! bin/app.dll\0", "!! obj/project.nuget.g.props\0", "!! obj/x.csproj.nuget.g.targets\0" })
                {
                    files.Clear();
                    var git = Happy(); git.Answers[status] = (0, noise);
                    var noiseBound = BindWith(git, files);
                    if (noiseBound.Checkout is null) throw new Exception($"local change [{noise.Replace("\0", " ")}] is not where an edit is decided and must not block binding: {noiseBound.Why}");
                }
                // everything an edit is decided from
                foreach (var drift in new[] { " M src/App.csproj\0", "M  src/App.csproj\0", "MM src/App.csproj\0", "AM src/New.csproj\0", "?? Directory.Build.props\0", "?? src/Worker/Worker.csproj\0", "?? global.json\0", "?? NuGet.Config\0", "?? src/packages.config\0", "?? src/packages.lock.json\0", "!! src/Generated.props\0", "!! Directory.Build.targets\0", "R  renamed.csproj\0old.csproj\0", " D src/App.csproj\0" })
                {
                    files.Clear();
                    var git = Happy(); git.Answers[status] = (0, drift);
                    var refused = BindWith(git, files);
                    var path = drift.Substring(3).Split('\0')[0];
                    var name = drift.StartsWith("R", StringComparison.Ordinal) ? "old.csproj" : path;
                    Refused(refused.Checkout, refused.Why, files, name);
                    if (!Why(refused.Why).Contains("the working tree differs from HEAD where an edit is decided", StringComparison.Ordinal)) throw new Exception($"[{drift.Replace("\0", " ")}] was refused for another reason: {refused.Why}");
                }
                // revision and identity
                var table = new (string What, Action<ScriptedGit> Arrange, string Reason)[]
                {
                    ("HEAD moved", g => g.Answers[head] = (0, other + "\n"), "the checkout is at 222222222222; the evidence was taken at 111111111111"),
                    ("a directory inside a repository", g => g.Answers[top] = (0, Path.Combine(checkout, "src") + "\n"), "the checkout is a part of a git repository, not the repository itself"),
                    ("no origin", g => g.Answers[origin] = (128, ""), "the repository has no origin remote: its identity cannot be checked against the evidence"),
                    ("another repository's origin", g => g.Answers[origin] = (0, "git@example.invalid:org/other.git\n"), "no repository in the evidence is the one 'git@example.invalid:org/other.git' names"),
                    ("no commit yet", g => g.Answers[head] = (128, ""), "neither a git repository at a commit nor a tree with a verified snapshot descriptor"),
                    ("a short HEAD", g => g.Answers[head] = (0, "1111111\n"), "neither a git repository at a commit nor a tree with a verified snapshot descriptor"),
                    ("status failed", g => g.Answers[status] = (128, ""), "the working tree cannot be compared with HEAD"),
                };
                foreach (var (what, arrange, reason) in table)
                {
                    files.Clear();
                    var git = Happy(); arrange(git);
                    var refused = BindWith(git, files);
                    Refused(refused.Checkout, refused.Why, files, reason);
                }
                files.Clear();
                var spanning = CheckoutBinding.Bind(checkout, _ => "org/repo", _ => null, r => (null, $"the evidence of {r} spans revisions 111111111111, 222222222222: a checkout cannot be verified against both"), Happy(), files);
                Refused(spanning.Checkout, spanning.Why, files, "spans revisions 111111111111, 222222222222");
                files.Clear();
                var noRevision = CheckoutBinding.Bind(checkout, OriginOf, _ => null, _ => (null, "the evidence of org/repo names no revision"), Happy(), files);
                Refused(noRevision.Checkout, noRevision.Why, files, "names no revision");
                files.Clear();
                var absent = CheckoutBinding.Bind(Path.Combine(root, "no-such-dir"), OriginOf, _ => null, RevisionOf, Happy(), files);
                Refused(absent.Checkout, absent.Why, files, "checkout not found");
            });

            Case("checkout-bind-git-reads (in a bound git checkout a file is read only when it is part of the evidence's revision and equal to it; the path is handed to git literally)", () =>
            {
                var bad = new List<string>();
                var files = new CountingFiles();
                var git = Happy();
                var c = BindWith(git, files).Checkout ?? throw new Exception("did not bind: " + Why(BindWith(Happy(), files).Why));
                var text = c.Read("src/App.csproj");
                if (!text.Read || text.Text != project) bad.Add("a tracked, unchanged file did not read with its own text");
                if (!git.Asked.Contains(tracked) || !git.Asked.Contains(diff)) bad.Add($"git was not asked whether the file is part of HEAD and equal to it ({string.Join(" | ", git.Asked)})");
                if (!git.Asked.Any(a => a.Contains(":(top,literal)src/App.csproj", StringComparison.Ordinal))) bad.Add("the path did not reach git as a literal, exact pathspec");
                files.Clear();
                if (c.Read("src/App.csproj").Read && files.ContentCalls != 0) bad.Add("a second read must cost nothing");
                foreach (var (what, arrange, reason) in new (string, Action<ScriptedGit>, string)[]
                {
                    ("not in HEAD", g => g.Answers[tracked] = (1, ""), "is not part of the revision the evidence was taken at"),
                    ("differs from HEAD", g => g.Answers[diff] = (1, ""), "differs from the revision the evidence was taken at"),
                })
                {
                    files.Clear();
                    var g2 = Happy(); arrange(g2);
                    var c2 = BindWith(g2, files).Checkout ?? throw new Exception("did not bind");
                    var refused = c2.Read("src/App.csproj");
                    if (refused.Read || refused.Text is not null || Why(refused.Why) != reason) bad.Add($"[{what}] came back as text or for another reason ({refused.Why})");
                    if (files.Calls.Any(x => x.StartsWith("read:", StringComparison.Ordinal))) bad.Add($"[{what}] was read before it was shown to be unverifiable");
                }
                if (bad.Count > 0) throw new Exception($"{bad.Count} read check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-bind-snapshot (a tree with a snapshot descriptor binds without git — to the evidence repository it names, at the evidence's revision — and reads only the files it lists, by digest; otherwise it is refused by name)", () =>
            {
                var bad = new List<string>();
                var tree = Path.Combine(root, "tree");
                Directory.CreateDirectory(Path.Combine(tree, "src"));
                File.WriteAllText(Path.Combine(tree, "src", "App.csproj"), project);
                string? Named(string name) => name == "https://example.invalid/org/repo.git" ? "org/repo" : null;
                (BoundCheckout? Checkout, string? Why) BindTree(CountingFiles files) => CheckoutBinding.Bind(tree, _ => null, Named, RevisionOf, new ScriptedGit(), files);
                var descriptor = Path.Combine(tree, CheckoutBinding.SnapshotFileName);
                var physical = BoundCheckout.Canonicalize(tree, new RealCheckoutFiles())!;
                // Check the recorded spelling, not filesystem identity: even a case-only alias is a different read.
                var expectedRead = "read:" + Path.Combine(physical, CheckoutBinding.SnapshotFileName);
                bool UnexpectedRead(string call) => call.StartsWith("read:", StringComparison.Ordinal)
                    && !string.Equals(call, expectedRead, StringComparison.Ordinal);
                if (UnexpectedRead(expectedRead)) bad.Add("the descriptor read was rejected");
                if (!UnexpectedRead("read:" + Path.Combine(physical, ".UA-SNAPSHOT.JSON"))) bad.Add("case-only descriptor alias accepted");
                if (!UnexpectedRead("read:" + Path.Combine(physical, "child", CheckoutBinding.SnapshotFileName))) bad.Add("nested descriptor accepted");
                void Want(string what, CountingFiles files, string? why, BoundCheckout? bound)
                {
                    if (bound is not null || string.IsNullOrWhiteSpace(why) || !Why(why).Contains(what, StringComparison.Ordinal)) bad.Add($"[{what}] was refused for another reason or came back bound ({Why(why)})");
                    // the descriptor itself is the one file binding reads: it is what names the repository and the revision
                    if (files.Calls.Any(UnexpectedRead)) bad.Add($"[{what}] content was read before the tree was bound: {string.Join(" | ", files.Calls)}");
                }
                // the descriptor is written over the tree as it stands
                CheckoutBinding.WriteSnapshotDescriptor(tree, "https://example.invalid/org/repo.git", sha);
                var files0 = new CountingFiles();
                var git0 = new ScriptedGit();
                var aliasFiles = new CountingFiles();
                var home = Path.GetDirectoryName(physical)!;
                var alias = Path.Combine(home, "fake-tree");
                Directory.CreateDirectory(alias);
                aliasFiles.Links[alias] = Path.Combine(home, "fake-child", "..");
                aliasFiles.Links[Path.Combine(home, "fake-child")] = Path.Combine(physical, "src");
                if (CheckoutBinding.Bind(alias, _ => null, Named, RevisionOf, new ScriptedGit(), aliasFiles).Checkout?.Root != physical)
                    bad.Add("standalone snapshot through absolute parent-step chain refused");
                // Linked worktrees use a file, regular clones a directory. Neither can opt out of Git binding.
                var marker = Path.Combine(tree, ".git");
                File.WriteAllText(marker, "gitdir: synthetic");
                try
                {
                    if (BindTree(new CountingFiles()).Checkout is not null) bad.Add("descriptor overrode a Git worktree");
                }
                finally { File.Delete(marker); }
                try
                {
                    File.CreateSymbolicLink(marker, "missing-git-dir");
                    try { if (BindTree(new CountingFiles()).Checkout is not null) bad.Add("descriptor overrode dangling Git marker"); }
                    finally { File.Delete(marker); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                { Console.WriteLine($"note: dangling Git marker check skipped ({ex.GetType().Name})"); }
                try
                {
                    Directory.CreateSymbolicLink(marker, "missing-dir");
                    try { if (BindTree(new CountingFiles()).Checkout is not null) bad.Add("dangling directory Git marker accepted"); }
                    finally { if (OperatingSystem.IsWindows()) Directory.Delete(marker); else File.Delete(marker); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                { Console.WriteLine($"note: dangling directory marker skipped ({ex.GetType().Name})"); }
                var parentMarker = Path.Combine(root, ".git");
                Directory.CreateDirectory(parentMarker);
                try
                {
                    if (BindTree(new CountingFiles()).Checkout is not null) bad.Add("nested descriptor bypassed Git binding");
                }
                finally { Directory.Delete(parentMarker); }
                var bound = CheckoutBinding.Bind(tree, _ => null, Named, RevisionOf, git0, files0);
                var c = bound.Checkout ?? throw new Exception("a tree with a matching descriptor did not bind: " + Why(bound.Why));
                if (!c.Verified || c.Repo != "org/repo" || c.Revision != sha || !c.How.StartsWith("snapshot .ua-snapshot.json", StringComparison.Ordinal)) bad.Add($"bound wrongly: {c.How}");
                if (git0.Asked.Count != 0) bad.Add("git was asked about a tree that carries a snapshot descriptor");
                if (c.Read("src/App.csproj").Text != project) bad.Add("a listed, digest-equal file did not read with its own text");
                var outsideText = c.Read("../outside/App.csproj");
                if (outsideText.Read || outsideText.Text is not null) bad.Add("a path outside the tree read");
                try { c.Write(appFull, "x"); bad.Add("a verified snapshot accepted a write"); }
                catch (Exception ex) when (ex is InvalidOperationException) { }
                // a file that changed after the descriptor was written
                File.WriteAllText(Path.Combine(tree, "src", "App.csproj"), project.Replace("1.0.0", "9.9.9", StringComparison.Ordinal));
                var files1 = new CountingFiles();
                var changed = (BindTree(files1).Checkout ?? throw new Exception("did not bind")).Read("src/App.csproj");
                if (changed.Read || changed.Text is not null || Why(changed.Why) != "differs from the verified snapshot") bad.Add($"a file that differs from the snapshot read ({changed.Why})");
                if (changed.Text?.Contains("9.9.9", StringComparison.Ordinal) == true) bad.Add("the changed text came back");
                File.WriteAllText(Path.Combine(tree, "src", "App.csproj"), project);
                // a file the snapshot does not list
                File.WriteAllText(Path.Combine(tree, "src", "New.csproj"), project);
                var files2 = new CountingFiles();
                var unlisted = (BindTree(files2).Checkout ?? throw new Exception("did not bind")).Read("src/New.csproj");
                if (unlisted.Read || unlisted.Text is not null || Why(unlisted.Why) != "is in the checkout but not part of the verified snapshot") bad.Add($"an unlisted file read ({unlisted.Why})");
                File.Delete(Path.Combine(tree, "src", "New.csproj"));
                // a listed file that is gone
                var treeApp = Path.Combine(tree, "src", "App.csproj");
                File.Move(treeApp, treeApp + ".away");
                var files3 = new CountingFiles();
                var gone = (BindTree(files3).Checkout ?? throw new Exception("did not bind")).Read("src/App.csproj");
                File.Move(treeApp + ".away", treeApp);
                if (gone.Read || gone.Why != SiteText.Missing) bad.Add($"a listed file that is gone read ({gone.Why})");
                // the descriptor itself
                string Descriptor() => File.ReadAllText(descriptor);
                var original = Descriptor();
                void WithDescriptor(string json, string what)
                {
                    File.WriteAllText(descriptor, json);
                    var f = new CountingFiles();
                    var refused = BindTree(f);
                    File.WriteAllText(descriptor, original);
                    Want(what, f, refused.Why, refused.Checkout);
                }
                WithDescriptor(Descriptor().Replace(sha, other, StringComparison.Ordinal), "the snapshot is revision 222222222222; the evidence was taken at 111111111111");
                WithDescriptor(Descriptor().Replace("example.invalid/org/repo.git", "example.invalid/org/other.git", StringComparison.Ordinal), "no repository in the evidence is named 'https://example.invalid/org/other.git'");
                WithDescriptor(Descriptor().Replace("\"immutable\":true", "\"immutable\":false", StringComparison.Ordinal), "does not state that the tree is immutable");
                WithDescriptor(Descriptor().Replace("ua-snapshot.v0", "ua-snapshot.v1", StringComparison.Ordinal), "not ua-snapshot.v0");
                WithDescriptor(Descriptor().Replace("\"commitSha\":\"" + sha + "\"", "\"commitSha\":\"\"", StringComparison.Ordinal), "names no repository or no revision");
                WithDescriptor("{ not json", "not valid JSON");
                WithDescriptor("[]", "not an object");
                WithDescriptor(Descriptor().Replace("\"src/App.csproj\"", "\"../x.csproj\"", StringComparison.Ordinal), "not repository-relative");
                WithDescriptor(Descriptor().Replace("\"src/App.csproj\"", "\"/x.csproj\"", StringComparison.Ordinal), "not repository-relative");
                WithDescriptor(Descriptor().Replace("\"src/App.csproj\"", "\"C:x.csproj\"", StringComparison.Ordinal), "not repository-relative");
                WithDescriptor(Descriptor().Replace("\"files\":{", "\"files\":[],\"unused\":{", StringComparison.Ordinal), "file list is not an object");
                File.WriteAllText(descriptor, original);
                var f4 = new CountingFiles();
                var two = CheckoutBinding.Bind(tree, _ => null, _ => null, RevisionOf, new ScriptedGit(), f4); // two evidence repositories answer to the name
                Want("no repository in the evidence is named", f4, two.Why, two.Checkout);
                var f5 = new CountingFiles();
                var none = CheckoutBinding.Bind(tree, _ => null, Named, _ => (null, "names no revision"), new ScriptedGit(), f5);
                Want("names no revision", f5, none.Why, none.Checkout);
                if (bad.Count > 0) throw new Exception($"{bad.Count} snapshot check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-bind-commit (a commit of a git repository is read only through its object database — the tree ua push would commit on top of: a refused path costs no git call, a link or a submodule entry is not a file, nothing is written; and a name that is not a commit, a base at another revision, an origin naming another repository or none, and a checkout that is not the repository itself each refuse by name before anything is read)", () =>
            {
                var bad = new List<string>();
                var K = ScriptedGit.K;
                var git = new ScriptedGit();
                git.Answers[K("rev-parse", "--verify", "--end-of-options", "main^{commit}")] = (0, sha + "\n");
                git.Answers[K("rev-parse", "--show-toplevel")] = (0, checkout + "\n");
                git.Answers[K("remote", "get-url", "origin")] = (0, "https://example.invalid/org/repo.git\n");
                git.Answers[K("ls-tree", sha, "--", ":(top,literal)src/App.csproj")] = (0, "100644 blob 3333333333333333333333333333333333333333\tsrc/App.csproj\n");
                git.Answers[K("ls-tree", sha, "--", ":(top,literal)src/Link.csproj")] = (0, "120000 blob 4444444444444444444444444444444444444444\tsrc/Link.csproj\n"); // a link: an entry whose text is a path
                git.Answers[K("ls-tree", sha, "--", ":(top,literal)src/Sub")] = (0, "160000 commit 5555555555555555555555555555555555555555\tsrc/Sub\n"); // a submodule: a commit of another repository
                git.Answers[K("cat-file", "blob", sha + ":src/App.csproj")] = (0, project);
                git.Answers[K("cat-file", "blob", sha + ":src/Link.csproj")] = (0, "../outside/App.csproj"); // never asked: a link is not followed
                git.Answers[K("ls-tree", "-r", "--name-only", sha, "--", ":(top,literal)src")] = (0, "src/App.csproj\nsrc/Other.fsproj\nsrc/notes.txt\n");
                string? Named(string origin) => origin.Contains("example.invalid/org/repo", StringComparison.Ordinal) ? "org/repo" : null;
                (string? Revision, string Why) At(string repo) => (sha, "");
                (string? Revision, string Why) None(string repo) => (null, $"the evidence of {repo} names no revision: nothing in a checkout can be verified against it");
                bool Content(IEnumerable<string> asked) => asked.Any(a => a.StartsWith("cat-file", StringComparison.Ordinal) || a.StartsWith("ls-tree", StringComparison.Ordinal));

                var files = new CountingFiles();
                var (c, why0) = CheckoutBinding.BindCommit(checkout, "main", Named, At, git, files);
                if (c is null) throw new Exception("a commit of a repository whose origin names the evidence repository did not bind: " + Why(why0));
                if (!c.Verified || c.Repo != "org/repo" || c.Revision != sha || c.Immutable || !c.How.StartsWith("git commit 111111111111", StringComparison.Ordinal) || !c.How.Contains("'main'", StringComparison.Ordinal)) bad.Add($"bound wrongly: {c.How}");
                if (files.Calls.Any(call => call.StartsWith("read:", StringComparison.Ordinal))) bad.Add($"the working tree's content was read to bind a commit: {string.Join(" | ", files.Calls)}");
                // an entry of the commit reads with the text the commit holds — not the working tree's
                File.WriteAllText(appFull, "<Project>local change</Project>\n"); // the checkout's own file: irrelevant to the commit's tree
                git.Asked.Clear();
                var text = c.Read("src/App.csproj");
                if (!text.Read || text.Text != project) bad.Add("an entry of the commit did not read with the commit's text");
                if (text.Text!.Contains("local change", StringComparison.Ordinal)) bad.Add("the working tree's file was read in place of the commit's");
                var contentCalls = git.Asked.Count(a => a.StartsWith("cat-file", StringComparison.Ordinal));
                if (contentCalls != 1) bad.Add($"one read must cost one content call (got {contentCalls})");
                if (c.Read("src/App.csproj").Text != project || git.Asked.Count(a => a.StartsWith("cat-file", StringComparison.Ordinal)) != 1) bad.Add("a second read of one entry must cost nothing");
                // a refused path costs no git call at all
                foreach (var (path, shown) in new (string, string)[] { ("../outside/App.csproj", "a parent path"), ("/etc/hosts", "an absolute path"), ("", "an empty path"), ("src/./App.csproj", "a dot segment"), ("src\\..\\..\\outside\\App.csproj", "a backslash parent"), ("file:stream", "a stream"), ("src/App.csproj\n", "a newline"), ("https://example.invalid/org/repo", "a URL") })
                {
                    git.Asked.Clear();
                    var (absolute, why) = c.Resolve(path);
                    var refused = c.Read(path);
                    if (absolute is not null || refused.Read || refused.Text is not null) bad.Add($"[{shown}] came back resolved or as text");
                    if (string.IsNullOrWhiteSpace(why) || string.IsNullOrWhiteSpace(refused.Why)) bad.Add($"[{shown}] refused without a reason");
                    if (git.Asked.Count != 0) bad.Add($"[{shown}] cost {git.Asked.Count} git call(s): {string.Join(" | ", git.Asked)}");
                }
                // a link, a submodule and an absent path are not files: each is asked of the tree's index alone, and nothing is read
                foreach (var path in new[] { "src/Link.csproj", "src/Sub", "src/Missing.csproj" })
                {
                    git.Asked.Clear();
                    var notAFile = c.Read(path);
                    if (notAFile.Read || notAFile.Text is not null || notAFile.Why != SiteText.Missing) bad.Add($"[{path}] read ({notAFile.Why})");
                    if (git.Asked.Any(a => a.StartsWith("cat-file", StringComparison.Ordinal))) bad.Add($"[{path}] content was read: {string.Join(" | ", git.Asked)}");
                    if (notAFile.Text?.Contains(marker, StringComparison.Ordinal) == true) bad.Add($"[{path}] followed a link out of the commit");
                }
                // the tree is listed through git, and never written to
                git.Asked.Clear();
                var listed = c.ProjectFilesUnder("src");
                if (string.Join(",", listed.Select(x => x.Relative)) != "src/App.csproj,src/Other.fsproj") bad.Add($"the commit's project files were not listed through git ({string.Join(",", listed.Select(x => x.Relative ?? x.Why))})");
                try { c.Write(c.Resolve("src/App.csproj").Absolute!, "x"); bad.Add("a commit's tree accepted a write"); }
                catch (Exception ex) when (ex is InvalidOperationException) { }
                // what the listing could not know is the tree's own account, asked of git each time: a link and a
                // submodule are named; a listing git could not make is a gap in itself — never an empty tree
                git.Answers[K("ls-tree", "-r", "-z", sha)] = (0, "100644 blob 3333333333333333333333333333333333333333\tsrc/App.csproj\u0000120000 blob 4444444444444444444444444444444444444444\tsrc/Link\u0000160000 commit 5555555555555555555555555555555555555555\tsrc/Sub\u0000");
                var gaps = c.ProjectListingGaps();
                if (string.Join(" | ", gaps) != "src/Link is a link and was not followed | src/Sub is a submodule and was not read") bad.Add($"the listing's gaps must name the link and the submodule (got [{string.Join(" | ", gaps)}])");
                git.Answers[K("ls-tree", "-r", "-z", sha)] = (128, "");
                if (c.ProjectListingGaps().Count != 1 || !c.ProjectListingGaps()[0].StartsWith("the commit's tree could not be listed", StringComparison.Ordinal)) bad.Add($"a listing git could not make must be one gap (got [{string.Join(" | ", c.ProjectListingGaps())}])");
                File.WriteAllText(appFull, project);

                // ---- refusals, each by name and before anything of the tree is read ----
                ScriptedGit Probe() // the bound repository's answers, recorded afresh
                {
                    var probe = new ScriptedGit();
                    foreach (var kv in git.Answers) probe.Answers[kv.Key] = kv.Value;
                    return probe;
                }
                (BoundCheckout? Checkout, string? Why) BindWith(string revision, Func<string, string?> named, Func<string, (string? Revision, string Why)> at, ScriptedGit probe)
                    => CheckoutBinding.BindCommit(checkout, revision, named, at, probe, new CountingFiles());
                void RefusedBy(string what, (BoundCheckout? Checkout, string? Why) bound, ScriptedGit probe, string reason)
                {
                    if (bound.Checkout is not null || string.IsNullOrWhiteSpace(bound.Why) || !bound.Why.Contains(reason, StringComparison.Ordinal)) bad.Add($"[{what}] was not refused as expected [{reason}] (got [{Why(bound.Why)}])");
                    if (Content(probe.Asked)) bad.Add($"[{what}] the tree was read before the binding held: {string.Join(" | ", probe.Asked)}");
                }
                var p1 = Probe(); p1.Answers.Remove(K("rev-parse", "--verify", "--end-of-options", "main^{commit}"));
                RefusedBy("a name that is not a commit", BindWith("main", Named, At, p1), p1, "'main' is not a commit in the repository");
                var p2 = Probe(); p2.Answers[K("rev-parse", "--verify", "--end-of-options", "main^{commit}")] = (0, other + "\n");
                RefusedBy("a base at another revision", BindWith("main", Named, At, p2), p2, $"'main' is at {other[..12]}; the evidence was taken at {sha[..12]}");
                var p3 = Probe();
                RefusedBy("an origin naming another repository", BindWith("main", _ => null, At, p3), p3, "no repository in the evidence is the one 'https://example.invalid/org/repo.git' names");
                var p4 = Probe(); p4.Answers[K("remote", "get-url", "origin")] = (128, "");
                RefusedBy("no origin", BindWith("main", Named, At, p4), p4, "the repository has no origin remote: its identity cannot be checked against the evidence");
                var p5 = Probe();
                RefusedBy("evidence that names no revision", BindWith("main", Named, None, p5), p5, "names no revision");
                var p6 = Probe(); p6.Answers[K("rev-parse", "--show-toplevel")] = (0, root + "\n");
                RefusedBy("a checkout that is part of a repository", BindWith("main", Named, At, p6), p6, "the checkout is a part of a git repository, not the repository itself");
                var p7 = new ScriptedGit();
                RefusedBy("a checkout that is not there", CheckoutBinding.BindCommit(Path.Combine(root, "nowhere"), "main", Named, At, p7), p7, "checkout not found");
                // a name reaches git as ONE argument, and is a commit or nothing
                var p8 = new ScriptedGit();
                RefusedBy("a name that carries options", CheckoutBinding.BindCommit(checkout, "main --exec=anything", Named, At, p8), p8, "is not a commit in the repository");
                if (!p8.Asked.SequenceEqual([K("rev-parse", "--verify", "--end-of-options", "main --exec=anything^{commit}")])) bad.Add($"an unverified name reached git as anything but one argument: {string.Join(" | ", p8.Asked)}");
                if (bad.Count > 0) throw new Exception($"{bad.Count} commit-binding check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-identity (an origin names an evidence repository by host and path when the evidence has both, else by name and only when one repository carries it; two candidates are never a guess)", () =>
            {
                var bad = new List<string>();
                void Same(string what, (string Host, string Path) got, string host, string path) { if (got.Host != host || got.Path != path) bad.Add($"{what}: ({got.Host}, {got.Path}) want ({host}, {path})"); }
                Same("https origin", CheckoutBinding.IdentityOfOrigin("https://github.com/org/rep.git"), "github.com", "org/rep");
                Same("scp origin", CheckoutBinding.IdentityOfOrigin("git@github.com:org/rep.git"), "github.com", "org/rep");
                Same("ssh origin", CheckoutBinding.IdentityOfOrigin("ssh://git@github.com/org/rep.git"), "github.com", "org/rep");
                Same("local bare origin", CheckoutBinding.IdentityOfOrigin(Path.Combine(root, "x", "rep.git")), "", "rep");
                Same("file origin", CheckoutBinding.IdentityOfOrigin("file:///srv/git/rep.git"), "", "rep");
                Same("windows local origin", CheckoutBinding.IdentityOfOrigin(@"C:\git\rep.git"), "", "rep");
                Same("a name", CheckoutBinding.IdentityOfOrigin("rep"), "", "rep");
                Same("evidence key with a host", CheckoutBinding.IdentityOfEvidence("github.com/org/rep"), "github.com", "org/rep");
                Same("evidence key scp-shaped", CheckoutBinding.IdentityOfEvidence("git@github.com:org/rep"), "github.com", "org/rep");
                Same("evidence key by name", CheckoutBinding.IdentityOfEvidence("rep"), "", "rep");
                string? By(string origin, params string[] keys) => CheckoutBinding.RepoForOrigin(origin, keys);
                var hosted = new[] { "github.com/org/rep", "example.invalid/org/rep", "rep" };
                if (By("https://github.com/org/rep.git", hosted) != "github.com/org/rep") bad.Add("a hosted origin must bind to the evidence key with its host and path");
                if (By("git@github.com:org/rep.git", hosted) != "github.com/org/rep") bad.Add("the scp spelling of the same origin must bind to the same key");
                if (By("https://GitHub.COM/org/rep.git", hosted) != "github.com/org/rep") bad.Add("a host is case-insensitive");
                if (By("https://github.com/org/Rep.git", hosted) != null) bad.Add("a path is case-exact: another repository");
                if (By("https://example.invalid/org/rep.git", hosted) != "example.invalid/org/rep") bad.Add("the same path on another host is that host's repository");
                if (By("https://gitlab.com/org/rep.git", hosted) != "rep") bad.Add("an origin no key matches by host binds to the one evidence repository of that name, as a bare-name key allows");
                if (By(Path.Combine(root, "x", "rep.git"), new[] { "rep" }) != "rep") bad.Add("a local origin binds to the one evidence repository of that name");
                if (By(Path.Combine(root, "x", "rep.git"), hosted) != "rep") bad.Add("a local origin binds to the one evidence repository that is a bare name");
                if (By(Path.Combine(root, "x", "rep.git"), new[] { "a/rep", "b/rep" }) != null) bad.Add("two candidate repositories are never a guess");
                if (By(Path.Combine(root, "x", "rep.git"), new[] { "github.com/org/rep" }) != null) bad.Add("a local origin is not a hosted repository");
                if (By("https://github.com/org/util.git", new[] { "github.com/org/util", "github.com/other/util" }) != "github.com/org/util") bad.Add("a full match outranks a same-named candidate");
                if (By("https://github.com/org/util.git", new[] { "a/util", "b/util" }) != null) bad.Add("two bare names are never a guess");
                if (By("", new[] { "rep" }) != null) bad.Add("an empty origin names nothing");
                if (bad.Count > 0) throw new Exception($"{bad.Count} identity check(s) wrong: " + string.Join("; ", bad));
            });

            Case("checkout-write (the reader's one write refuses a path outside the checkout and accepts one it resolved)", () =>
            {
                var files = new CountingFiles();
                var reader = BoundCheckout.Contained(checkout, files);
                var bad = new List<string>();
                try { reader.Write(Path.Combine(outside, "App.csproj"), "x"); bad.Add("a write outside the checkout was accepted"); }
                catch (Exception ex) when (ex is InvalidOperationException) { }
                try { reader.Write(Path.Combine(root, "repo-2", "x.csproj"), "x"); bad.Add("a write beside the checkout was accepted"); }
                catch (Exception ex) when (ex is InvalidOperationException) { }
                if (Directory.Exists(Path.Combine(root, "repo-2"))) bad.Add("a refused write left something behind");
                var (inside, _) = reader.Resolve("src/App.csproj");
                files.Clear();
                reader.Write(inside!, project);
                if (File.ReadAllText(appFull) != project || files.Calls.Count != 1 || !files.Calls[0].StartsWith("write:", StringComparison.Ordinal)) bad.Add("a write inside the checkout did not write exactly that file");
                if (bad.Count > 0) throw new Exception(string.Join("; ", bad));
            });
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // deterministically "unsort" arrays (reverse) to simulate shuffled inputs
    // ---- dependency-graph v0 (docs/contracts/ua-dependency-graph-v0.md §16) ----
    // Every case reads the graph the way a consumer does — through the EMITTED text, never through the
    // builder's own structures — so a writer bug cannot hide behind a builder bug, nor the reverse.
    static void GraphSelfTest(string fixturesRoot, Action<string> ok, Action<string> fail)
    {
        void Case(string name, Action body)
        {
            try { body(); ok(name); }
            catch (Exception ex) { fail($"{name}: {ex.Message}"); }
        }
        string Dir(string name) => Path.Combine(fixturesRoot, name);
        string Emit(string dir) => Graph.Write(Graph.Build(LoadEngine(dir), dir));
        static JsonElement Root(string text) => JsonDocument.Parse(text).RootElement.Clone();
        static string Val(JsonElement e, string path) => e.GetProperty(path.Split('.')[0]).GetProperty(path[(path.IndexOf('.') + 1)..]).GetString()!;
        // the document minus the two members raw input bytes legitimately move (§9)
        static string Neutral(string text)
        {
            var node = JsonNode.Parse(text)!;
            node["digest"]!["value"] = "";
            node["snapshot"]!["inputSha256"] = new JsonObject();
            return node.ToJsonString();
        }

        var graphFixtures = Directory.GetDirectories(fixturesRoot).OrderBy(d => d, StringComparer.Ordinal)
            .Where(d => File.Exists(Path.Combine(d, "golden", "dependency-graph.v0.json"))).Select(d => Path.GetFileName(d)!).ToList(); // every entry is a real directory: the name is never null
        var generator = Graph.Generator();

        Case($"dependency-graph-goldens ({graphFixtures.Count} fixtures: bytes with the golden re-anchored to this build's generator; both digests verify from the emitted text; a second build is byte-identical)", () =>
        {
            if (graphFixtures.Count != 14) throw new Exception($"expected the graph corpus — 12 synthetic fixtures plus F-registry (the older-fixture shape) and F-ci (real committed scans through ingest) — found {graphFixtures.Count}");
            foreach (var name in graphFixtures)
            {
                var emitted = Emit(Dir(name));
                if (emitted.Contains('\r')) throw new Exception($"{name}: output contains CR");
                // a golden names the build that wrote it (its generator carries the assembly's informational
                // version, commit included) — everything else must be byte-identical under any build
                var anchored = Graph.Reanchor(File.ReadAllText(Path.Combine(Dir(name), "golden", "dependency-graph.v0.json")), generator);
                if (anchored != emitted) { Console.WriteLine($"  {name} (golden re-anchored vs emitted):"); DumpDiff(anchored, emitted); throw new Exception($"{name}: emitted graph differs from its golden"); }
                if (!Graph.VerifyDigests(emitted)) throw new Exception($"{name}: both digests must verify from the emitted text");
                if (Emit(Dir(name)) != emitted) throw new Exception($"{name}: a second build must be byte-identical");
            }
        });

        // §9 / §12: the semantic order is never a function of input file order — every array in every
        // input reversed (the corpus permutation stand-in) gives the same evidence and another snapshot
        foreach (var name in graphFixtures)
            Case($"graph-permutation:{name}", () =>
            {
                var baseline = Emit(Dir(name));
                var scratch = Path.Combine(Path.GetTempPath(), "ua-gperm-" + Guid.NewGuid().ToString("N")[..8]);
                CopyDir(Path.Combine(Dir(name), "input"), Path.Combine(scratch, "input"));
                foreach (var f in Directory.GetFiles(Path.Combine(scratch, "input")))
                    File.WriteAllText(f, CanonicalJson(JsonDocument.Parse(File.ReadAllText(f)).RootElement));
                var permuted = Emit(scratch);
                Directory.Delete(scratch, true);
                if (Val(Root(permuted), "semanticDigest.value") != Val(Root(baseline), "semanticDigest.value")) throw new Exception("semanticDigest must not be a function of input order");
                if (Neutral(permuted) != Neutral(baseline)) throw new Exception("the evidence must be identical under reordered input records");
            });

        Case("graph-reordered-bytes (the same evidence as F-graph-multi-package under reordered input BYTES: equal semanticDigest, a different snapshot and a different document digest)", () =>
        {
            var a = Root(Emit(Dir("F-graph-multi-package")));
            var b = Root(Emit(Dir("F-graph-neg-reordered-bytes")));
            if (Val(a, "semanticDigest.value") != Val(b, "semanticDigest.value")) throw new Exception("reordered source bytes must keep the semanticDigest");
            if (Val(a, "digest.value") == Val(b, "digest.value")) throw new Exception("reordered source bytes are a new document identity");
            var shaA = a.GetProperty("snapshot").GetProperty("inputSha256");
            var shaB = b.GetProperty("snapshot").GetProperty("inputSha256");
            if (!shaA.EnumerateObject().Any(x => x.Value.GetString() != shaB.GetProperty(x.Name).GetString())) throw new Exception("the raw-byte input hashes must differ");
        });

        // ---- the §11 reference reader, exactly as the contract states the rules ----
        static (SortedSet<string> Direct, SortedSet<string> Transitive, SortedSet<string> Unclassified, Dictionary<string, string> Others, Dictionary<string, string> Siblings, string Publication) ReadImpact(JsonElement g, string package)
        {
            var ord = StringComparer.Ordinal;
            var direct = new SortedSet<string>(ord); var transitive = new SortedSet<string>(ord); var unclassified = new SortedSet<string>(ord);
            var anyEdge = new HashSet<string>(ord);
            foreach (var e in g.GetProperty("dependencies").EnumerateArray())
            {
                var from = e.GetProperty("from");
                if (from.TryGetProperty("repo", out var fr) && !anyEdge.Contains(fr.GetString()!)) anyEdge.Add(fr.GetString()!);
                if (!string.Equals(e.GetProperty("to").GetProperty("packageId").GetString(), package, StringComparison.OrdinalIgnoreCase)) continue;
                var repo = from.GetProperty("repo").GetString()!;
                switch (e.GetProperty("relation").GetString())
                {
                    case "declared": case "proven-direct": direct.Add(repo); break;            // rule 1
                    case "proven-transitive": transitive.Add(repo); break;                     // rule 2: provable closure only
                    case "proven-unclassified": unclassified.Add(repo); break;                  // rule 3: exposed, classification unknown — NOT direct
                    default: break;                                                            // unproven is nothing; pack-dependency is producer-side, never a consumer fact
                }
            }
            var producerRepos = new SortedSet<string>(ord);
            var siblings = new Dictionary<string, string>(ord);
            foreach (var p in g.GetProperty("packages").EnumerateArray())
            {
                var id = p.GetProperty("packageId").GetString()!;
                var mine = string.Equals(id, package, StringComparison.OrdinalIgnoreCase);
                foreach (var pr in p.GetProperty("producers").EnumerateArray())
                {
                    var repo = pr.GetProperty("repo").GetString()!;
                    if (mine) producerRepos.Add(repo);
                    else siblings[repo + "/" + id] = repo; // filled once the producer's repos are known
                }
            }
            // rule 5: a pack-dependency edge is directional and unversioned and establishes no mandatory
            // upgrade or co-deferral; shared membership and a shared publication group are not obligations;
            // no evidence is unknown too — never "unaffected"
            foreach (var k in siblings.Keys.ToList()) siblings[k] = producerRepos.Contains(siblings[k]) ? "unknown" : null!;
            foreach (var k in siblings.Where(k => k.Value is null).Select(k => k.Key).ToList()) siblings.Remove(k);
            var others = new Dictionary<string, string>(ord);
            foreach (var r in g.GetProperty("repos").EnumerateArray())
            {
                var repo = r.GetProperty("repo").GetString()!;
                if (direct.Contains(repo) || transitive.Contains(repo) || unclassified.Contains(repo) || producerRepos.Contains(repo)) continue;
                var c = r.GetProperty("coverage"); // rule 4: a negative conclusion needs complete scan AND complete per-project closure coverage
                others[repo] = c.GetProperty("scan").GetString() == "complete" && c.GetProperty("closureCoverage").GetProperty("status").GetString() == "complete" ? "none-evidenced" : "unknown";
            }
            // rule 7: no value in this contract establishes mandatory coordinated publication — the reader
            // states what it finds, and the corpus asserts it never finds an obligation vocabulary
            var forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mandatory", "required", "must", "obligation", "independent", "coordinated-mandatory", "mustPublishTogether" };
            var publication = "none-evidenced";
            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p2 in e.EnumerateObject()) { if (forbidden.Contains(p2.Name)) publication = "obligation-vocabulary"; Walk(p2.Value); }
                }
                else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x);
                else if (e.ValueKind == JsonValueKind.String && forbidden.Contains(e.GetString()!)) publication = "obligation-vocabulary";
            }
            Walk(g.GetProperty("publication"));
            return (direct, transitive, unclassified, others, siblings, publication);
        }
        static JsonElement Package(JsonElement g, string id) => g.GetProperty("packages").EnumerateArray().First(p => string.Equals(p.GetProperty("packageId").GetString(), id, StringComparison.OrdinalIgnoreCase));
        static JsonElement Producer(JsonElement g, string id) => Package(g, id).GetProperty("producers")[0];
        static JsonElement RepoRow(JsonElement g, string repo) => g.GetProperty("repos").EnumerateArray().First(r => r.GetProperty("repo").GetString() == repo);
        static List<string> PackEdges(JsonElement g) => g.GetProperty("dependencies").EnumerateArray().Where(e => e.GetProperty("relation").GetString() == "pack-dependency").Select(e => e.GetProperty("from").GetProperty("packageId").GetString() + "->" + e.GetProperty("to").GetProperty("packageId").GetString()).ToList();

        Case("graph-neg-one-project-closure (one project's lockfile in a two-project repo: closure coverage partial — the planner's unchanged rule says not-affected, the reader says unknown)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-one-project-closure")));
            var svc = RepoRow(g, "svc").GetProperty("coverage").GetProperty("closureCoverage");
            if (svc.GetProperty("status").GetString() != "partial") throw new Exception("svc closure coverage must be partial, got " + svc.GetProperty("status").GetString());
            var perProject = svc.GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("path").GetString()!, p => p.GetProperty("status").GetString()!);
            if (perProject["src/Api/Api.csproj"] != "complete" || perProject["src/Worker/Worker.csproj"] != "partial") throw new Exception("Api complete / Worker partial expected: " + string.Join(", ", perProject.Select(k => k.Key + "=" + k.Value)));
            var impact = ReadImpact(g, "Contoso.Core");
            if (!impact.Others.TryGetValue("svc", out var verdict) || verdict != "unknown") throw new Exception("a negative conclusion needs complete coverage — svc must read unknown");
            // the contrast the correction exists for: the planner cannot tell these repos apart
            var plan = Canonical.Write(LoadEngine(Dir("F-graph-neg-one-project-closure")).BuildPlan());
            if (!JsonDocument.Parse(plan).RootElement.GetProperty("repos").EnumerateArray().Any(r => r.GetProperty("repo").GetString() == "svc" && r.GetProperty("classification").GetString() == "not-affected"))
                throw new Exception("the unchanged planner still classifies svc not-affected (the presence of a lockfile suffices there) — this contrast is the fixture's point");
        });

        Case("graph-neg-unknown-directness (a closure row with unknown directness is proven-unclassified: exposed, not direct)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-unknown-directness")));
            var edge = g.GetProperty("dependencies").EnumerateArray().Single(e => e.GetProperty("from").GetProperty("repo").GetString() == "svc");
            if (edge.GetProperty("relation").GetString() != "proven-unclassified" || edge.GetProperty("dependencyRelation").GetString() != "unknown") throw new Exception("unknown directness must be proven-unclassified / unknown");
            var impact = ReadImpact(g, "Contoso.Core");
            if (impact.Direct.Contains("svc")) throw new Exception("unknown directness is NOT direct");
            if (!impact.Unclassified.Contains("svc")) throw new Exception("svc holds the package in its proven closure — exposed, classification unknown");
        });

        Case("graph-neg-unproven-transitive (a stale transitive row is unproven and supports no ripple claim)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-unproven-transitive")));
            var rows = g.GetProperty("dependencies").EnumerateArray().Where(e => e.GetProperty("from").GetProperty("repo").GetString() == "svc").ToList();
            if (rows.Count != 2 || rows.Any(e => e.GetProperty("relation").GetString() != "unproven")) throw new Exception("every stale deps.json row must be unproven: " + string.Join(",", rows.Select(e => e.GetProperty("relation").GetString())));
            if (rows.Any(e => e.GetProperty("evidence").GetProperty("freshness").GetString() != "stale")) throw new Exception("the upstream freshness placeholder rides verbatim");
            var impact = ReadImpact(g, "Contoso.Core");
            if (impact.Transitive.Contains("svc") || impact.Direct.Contains("svc")) throw new Exception("an unproven row supports no claim in either direction");
            if (impact.Others["svc"] != "unknown") throw new Exception("svc stays unknown");
        });

        Case("graph-neg-reference-direction (a pack dependency exists in one direction only and establishes no mandatory upgrade or co-deferral)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-reference-direction")));
            var edges = PackEdges(g);
            if (edges.Count != 1 || edges[0] != "Contoso.A->Contoso.B") throw new Exception("exactly one directional edge A->B expected: " + string.Join(",", edges));
            var refs = g.GetProperty("buildMembership").EnumerateArray().Where(m => m.GetProperty("basis").GetString() == "project-reference").ToList();
            if (refs.Count != 1 || refs[0].GetProperty("from").GetString() != "src/A/A.csproj" || refs[0].GetProperty("to").GetString() != "src/B/B.csproj") throw new Exception("the reference reads from the referencing project to the referenced one");
            foreach (var (p, sibling) in new[] { ("Contoso.B", "core/Contoso.A"), ("Contoso.A", "core/Contoso.B") })
            {
                var impact = ReadImpact(g, p);
                if (!impact.Siblings.TryGetValue(sibling, out var verdict) || verdict != "unknown") throw new Exception($"deferring {p}: sibling {sibling} must read unknown (with or without an edge between them)");
            }
        });

        Case("graph-neg-shared-not-mandatory (a shared repository, solution and workflow definition are evidence groups — never mandatory coordination)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-shared-not-mandatory")));
            var solution = g.GetProperty("buildMembership").EnumerateArray().Single(m => m.GetProperty("basis").GetString() == "solution");
            if (solution.GetProperty("membership").GetString() != "unknown" || solution.GetProperty("projects").GetArrayLength() != 0) throw new Exception("solution membership is never inferred");
            var groups = g.GetProperty("publication").EnumerateArray().ToDictionary(p => p.GetProperty("packageId").GetString()!, p => p.GetProperty("coordination")[0].GetProperty("group").GetString());
            if (groups["Contoso.X"] != groups["Contoso.Y"] || groups["Contoso.X"] != "core#workflow:.github/workflows/release.yml") throw new Exception("the shared workflow definition is evidenced for both");
            var impact = ReadImpact(g, "Contoso.X");
            if (impact.Publication != "none-evidenced") throw new Exception("no evidence in this contract establishes mandatory coordinated publication");
            if (impact.Siblings["core/Contoso.Y"] != "unknown") throw new Exception("a shared group is scope evidence, not an obligation");
        });

        Case("graph-neg-ambiguous-producer (two producing projects aggregate to the worst and every claim and project stays visible; two lanes on ONE project do not erase each other; disagreeing rows stay ambiguous)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-ambiguous-producer")));
            var amb = Producer(g, "Contoso.Amb");
            if (amb.GetProperty("packDependencyEvidence").GetProperty("status").GetString() != "unknown") throw new Exception("one project without evidence makes the producer unknown");
            if (!amb.GetProperty("projectPaths").EnumerateArray().Select(x => x.GetString()).ToHashSet().SetEquals(new[] { "src/Legacy/Legacy.csproj", "src/Current/Current.csproj" })) throw new Exception("every producing project stays visible");
            if (amb.GetProperty("claims").GetArrayLength() != 2) throw new Exception("every claim stays visible");
            var dual = Producer(g, "Contoso.Dual");
            if (dual.GetProperty("packDependencyEvidence").GetProperty("status").GetString() != "evidenced-empty") throw new Exception("a CI claim and a project claim for ONE project describe the same file — the complete read stands");
            if (dual.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("packDependencyEvidence").GetProperty("status").GetString()).ToHashSet().Count != 2) throw new Exception("each claim keeps its OWN status");
            if (Producer(g, "Contoso.Clash").TryGetProperty("producedVersion", out _)) throw new Exception("disagreeing rows: producedVersion is omitted, never guessed");
            if (Producer(g, "Contoso.ScanClash").TryGetProperty("producedVersion", out _)) throw new Exception("a scan contradicting itself across lanes: producedVersion is omitted");
            if (Producer(g, "Contoso.PubClash").GetProperty("publicationStatus").GetString() != "unknown") throw new Exception("disagreeing publication status reads unknown");
            var subjects = g.GetProperty("unknowns").EnumerateArray().Where(u => u.GetProperty("kind").GetString() == "producer-ambiguous").Select(u => u.GetProperty("subject").GetString()).ToList();
            if (subjects.Count != 3) throw new Exception("three ambiguous producers expected: " + string.Join(",", subjects));
        });

        Case("graph-positive-fixtures (multi-package, multi-solution, independent siblings, coordinated release, partial evidence — the shapes each fixture exists to carry)", () =>
        {
            var mp = Root(Emit(Dir("F-graph-multi-package")));
            var core = Producer(mp, "Contoso.Core"); var compat = Producer(mp, "Contoso.Core.Compat");
            if (core.GetProperty("projectPaths")[0].GetString() != compat.GetProperty("projectPaths")[0].GetString()) throw new Exception("one project packed under two ids shares one projectPath");
            var pack = core.GetProperty("packDependencyEvidence");
            if (pack.GetProperty("status").GetString() != "partial" || pack.GetProperty("unresolvedCount").GetInt32() != 1 || pack.GetProperty("omittedCount").GetInt32() != 2) throw new Exception("an unattributed reference and a truncated list are counted");
            if (PackEdges(mp).Count != 3) throw new Exception("two line-evidenced pack dependencies and one list-sourced one");
            if (Producer(mp, "Contoso.Infra").GetProperty("packDependencyEvidence").GetProperty("status").GetString() != "evidenced-empty") throw new Exception("project-file 0.4.2 saw none: evidenced-EMPTY, not unknown");

            var ms = Root(Emit(Dir("F-graph-multi-solution")));
            if (RepoRow(ms, "plat").GetProperty("solutions").GetArrayLength() != 2) throw new Exception("two solutions declared");
            if (ms.GetProperty("buildMembership").EnumerateArray().Count(m => m.GetProperty("basis").GetString() == "solution" && m.GetProperty("membership").GetString() == "unknown") != 2) throw new Exception("each solution file is an inventory fact with unknown membership");

            var ib = Root(Emit(Dir("F-graph-independent-siblings")));
            var v = ib.GetProperty("releaseUnits")[0].GetProperty("versioning");
            if (v.GetProperty("status").GetString() != "differs" || v.GetProperty("groups").EnumerateArray().Select(x => x.GetProperty("packages").GetArrayLength()).ToList().SequenceEqual(new[] { 8, 2 }) == false) throw new Exception("the F1b shape: eight packages on one major, two on another");
            if (ib.GetProperty("publication").EnumerateArray().Any(p => p.GetProperty("coordination").GetArrayLength() != 0)) throw new Exception("no coordination is evidenced for an operator-era fixture");

            var cr = Root(Emit(Dir("F-graph-coordinated-release")));
            var pub = cr.GetProperty("publication").EnumerateArray().ToDictionary(p => p.GetProperty("packageId").GetString()!, p => p);
            if (pub["Contoso.C3"].GetProperty("status").GetString() != "unpublished") throw new Exception("publication status is operator-declared and rides verbatim");
            var release = pub["Contoso.C1"].GetProperty("coordination")[0].GetProperty("group").GetString();
            if (new[] { "Contoso.C1", "Contoso.C2", "Contoso.C3" }.Any(id => pub[id].GetProperty("coordination")[0].GetProperty("group").GetString() != release) || pub["Contoso.C4"].GetProperty("coordination")[0].GetProperty("group").GetString() == release)
                throw new Exception("three producers share one workflow definition; the fourth is packed by another");
            if (!pub["Contoso.C2"].GetProperty("coordination")[0].GetProperty("claimSources").EnumerateArray().Any(x => x.GetString() == "ci-hint-workflow")) throw new Exception("the claim source says how the claim was made");

            var pe = Root(Emit(Dir("F-graph-partial-evidence")));
            if (RepoRow(pe, "multi").GetProperty("coverage").GetProperty("closureCoverage").GetProperty("status").GetString() != "complete") throw new Exception("one lockfile covering both declared frameworks completes the project");
            if (RepoRow(pe, "stale").GetProperty("coverage").GetProperty("closureCoverage").GetProperty("status").GetString() != "partial") throw new Exception("a stale build manifest is attributed to its project but proves nothing");
            if (RepoRow(pe, "arch").GetProperty("archived").GetBoolean() != true || RepoRow(pe, "ext").GetProperty("ownership").GetString() != "external") throw new Exception("archived and externally-owned repos ride as the engine reads them");
            if (RepoRow(pe, "gappy").GetProperty("coverage").GetProperty("scan").GetString() != "gaps") throw new Exception("scan gaps are stated, never erased");
            var spelled = pe.GetProperty("dependencies").EnumerateArray().Single(e => e.TryGetProperty("siteSpelling", out _));
            if (spelled.GetProperty("siteSpelling").GetString() != "contoso.core") throw new Exception("a case-variant site spelling is what an edit must match");
            if (pe.GetProperty("dependencies").EnumerateArray().Count(e => e.GetProperty("to").GetProperty("packageId").GetString() == "Contoso.Orphan") != 0) throw new Exception("a produced-but-unconsumed package has no incoming edge");
            if (Package(pe, "Contoso.Orphan").GetProperty("producers").GetArrayLength() != 1) throw new Exception("and is still a node with its producer");
            if (pe.GetProperty("unknowns").EnumerateArray().Any(u => u.GetProperty("kind").GetString() == "producer-unknown" && u.GetProperty("subject").GetString() == "Contoso.Orphan")) throw new Exception("a produced package is never producer-unknown");
            var impact = ReadImpact(pe, "Contoso.Core");
            if (!impact.Transitive.Contains("tcon") || impact.Direct.Contains("tcon")) throw new Exception("a transitive-only consumer is exposed with no edit site");
            if (!impact.Direct.Contains("multi") || !impact.Direct.Contains("arch") || !impact.Direct.Contains("ext") || !impact.Direct.Contains("cpx")) throw new Exception("every observed edge counts — archived, externally owned, central-pin fed");
            if (impact.Others["closed"] != "none-evidenced" || impact.Others["stale"] != "unknown") throw new Exception("only complete scan AND complete per-project coverage license a negative conclusion — a stale closure does not");
        });

        // F-ci is the one graph fixture whose inputs come from REAL committed scans through ingest —
        // what an estate looks like before anyone hand-shapes anything
        Case("graph-fci-real-scans (real committed scans: a scan contradicting itself across lanes stays ambiguous while registry.v1 keeps fusion's winner; an older CI-lane extractor carries no claim signal)", () =>
        {
            var g = Root(Emit(Dir("F-ci")));
            var core = Producer(g, "Contoso.Core");
            if (core.GetProperty("repo").GetString() != "both" || core.GetProperty("provenance").GetString() != "ci-defined") throw new Exception("the winning row as fusion recorded it");
            if (core.TryGetProperty("producedVersion", out _)) throw new Exception("the lanes disagree on version (9.9.9, 1.0.0) — producedVersion is omitted, never guessed");
            if (core.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("version").GetString()).ToHashSet().SetEquals(new[] { "9.9.9", "1.0.0" }) == false) throw new Exception("both claims stay visible with their own versions");
            if (!g.GetProperty("unknowns").EnumerateArray().Any(u => u.GetProperty("kind").GetString() == "producer-ambiguous" && u.GetProperty("subject").GetString() == "both/Contoso.Core")) throw new Exception("the disagreement is named");
            // the planner's model is unchanged: registry.v1 still carries fusion's single winner
            var registry = Root(Registry.Run(Dir("F-ci")).canonical!);
            var row = registry.GetProperty("producers").EnumerateArray().Single(p => p.GetProperty("repo").GetString() == "both");
            if (row.GetProperty("producedVersion").GetString() != "9.9.9" || row.GetProperty("provenance").GetString() != "ci-defined") throw new Exception("registry.v1 is untouched by the graph's stricter reading");
            foreach (var p in g.GetProperty("publication").EnumerateArray())
            {
                if (p.GetProperty("coordination").GetArrayLength() != 1) throw new Exception("each package is claimed by one workflow definition");
                if (p.GetProperty("coordination")[0].GetProperty("claimSources").GetArrayLength() != 0) throw new Exception("ci-workflow/0.1.0 carried no signal: HOW the claim was made is not evidenced — an empty list, never a guess");
            }
            if (g.GetProperty("packages").EnumerateArray().SelectMany(p => p.GetProperty("producers").EnumerateArray().ToList()).Any(pr => pr.GetProperty("packDependencyEvidence").GetProperty("status").GetString() != "unknown")) throw new Exception("project-file/0.3.0 emits no pack-dependency evidence: unknown, never empty");
            if (g.GetProperty("repos").EnumerateArray().Any(r => r.GetProperty("coverage").GetProperty("structure").GetString() != "evidenced")) throw new Exception("structure is evidenced through the real path");
        });

        // the worked example in the contract verifies under ua's OWN JCS writer — a second
        // implementation beside the node one the fixture validator runs over every golden
        Case("dependency-graph-example-digests (the contract's worked example: both digests verify under ua's JCS writer)", () =>
        {
            var path = Path.GetFullPath(Path.Combine(fixturesRoot, "..", "docs", "contracts", "examples", "dependency-graph.v0.example.json")); // beside the corpus, wherever the binary runs from
            var text = File.ReadAllText(path);
            if (!Graph.VerifyDigests(text)) throw new Exception("the committed worked example must verify under ua's own JCS implementation");
            // canonical form, stated the strong way: re-serializing the parsed example through the house
            // writer (its own generator, both digests recomputed) reproduces it byte for byte
            if (Graph.Reanchor(text, Root(text).GetProperty("generator").GetString()!) != text) throw new Exception("the example must already be in the house canonical form");
        });

        // ---- the real path: synthetic scans in the CURRENT upstream shape, through Ingest.Run ----
        Case("graph-ingest-real-path (facts.ndjson in the upstream shape through Ingest.Run: claims[], repo-structure.v0.json, lockfile dependencyCount; a malformed claim value drops only its row)", () =>
        {
            string Sha64(char ch) => new string(ch, 64);
            var evidenceRows = "[{\"Line\":7,\"IncludeHash\":\"" + Sha64('a') + "\",\"TargetProjectPath\":\"src/Abstractions/Abstractions.csproj\",\"PackageId\":\"Contoso.Abstractions\",\"PackageIdSource\":\"PackageId\",\"PackageIdProvenance\":\"declared\",\"TargetStartLine\":3,\"TargetEndLine\":3},"
                + "{\"Line\":9,\"IncludeHash\":\"" + Sha64('b') + "\",\"TargetProjectPath\":null,\"PackageId\":null,\"PackageIdSource\":null,\"PackageIdProvenance\":null,\"TargetStartLine\":null,\"TargetEndLine\":null}]";
            string Fact(string id, string type, string? projectPath, string file, int line, string extractor, string extractorVersion, Dictionary<string, object?> props) =>
                JsonSerializer.Serialize(new
                {
                    factId = id, scanId = "scan-graph", repo = "ri", commitSha = "c0ffee", projectPath, factType = type,
                    ruleId = "project.file.v1", evidenceTier = "Tier2Structural", sourceSymbol = (string?)null, targetSymbol = (string?)null, contractElement = (string?)null,
                    evidence = new { filePath = file, startLine = line, endLine = line, snippetHash = (string?)null, extractorId = extractor, extractorVersion },
                    properties = props,
                }, Json);
            var common = new Dictionary<string, object?> { ["ecosystem"] = "nuget", ["packageManager"] = "nuget" };
            Dictionary<string, object?> With(params (string K, object? V)[] kv) { var d = new Dictionary<string, object?>(common); foreach (var (k, v) in kv) d[k] = v; return d; }
            var facts = new List<string>
            {
                Fact("f-pj-lib", "ProjectDeclared", "src/Lib/Lib.csproj", "src/Lib/Lib.csproj", 1, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["path"] = "src/Lib/Lib.csproj" }),
                Fact("f-pj-abs", "ProjectDeclared", "src/Abstractions/Abstractions.csproj", "src/Abstractions/Abstractions.csproj", 1, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["path"] = "src/Abstractions/Abstractions.csproj" }),
                Fact("f-sln", "SolutionDeclared", null, "RI.sln", 1, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["path"] = "RI.sln" }),
                Fact("f-tfm-l", "TargetFrameworkDeclared", "src/Lib/Lib.csproj", "src/Lib/Lib.csproj", 3, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["targetFramework"] = "net10.0" }),
                Fact("f-tfm-a8", "TargetFrameworkDeclared", "src/Abstractions/Abstractions.csproj", "src/Abstractions/Abstractions.csproj", 3, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["targetFramework"] = "net8.0" }),
                Fact("f-tfm-a10", "TargetFrameworkDeclared", "src/Abstractions/Abstractions.csproj", "src/Abstractions/Abstractions.csproj", 3, "ProjectFileExtractor", "project-file/0.4.2", new Dictionary<string, object?> { ["targetFramework"] = "net10.0" }),
                Fact("f-ref", "PackageReferenced", "src/Lib/Lib.csproj", "src/Lib/Lib.csproj", 7, "ProjectFileExtractor", "project-file/0.4.2", With(("dependencyGroup", "build-file"), ("manifestKind", "csproj"), ("package", "Newtonsoft.Json"), ("packageName", "Newtonsoft.Json"), ("sourceKind", "build-file"), ("surfaceKind", "package-config"), ("targetFramework", ""), ("version", "13.0.3"))),
                Fact("f-lock", "PackageReferenced", null, "src/Lib/packages.lock.json", 5, "ProjectFileExtractor", "project-file/0.4.2", With(("dependencyGroup", "lockfile"), ("dependencyRelation", "direct"), ("lockfileHash", Sha64('c')), ("lockfilePath", "src/Lib/packages.lock.json"), ("manifestKind", "packages.lock.json"), ("package", "Contoso.Abstractions"), ("packageName", "Contoso.Abstractions"), ("sourceKind", "lockfile"), ("surfaceKind", "package-config"), ("targetFramework", "net10.0"), ("version", ""), ("resolvedVersion", "1.0.0"), ("dependencyNames", "Newtonsoft.Json"), ("dependencyCount", "1"))),
                Fact("f-pp-lib", "PackageProduced", "src/Lib/Lib.csproj", "src/Lib/Lib.csproj", 4, "ProjectFileExtractor", "project-file/0.4.2", With(("dependencyGroup", "PackageProduced"), ("manifestKind", "csproj"), ("package", "Contoso.Lib"), ("packageName", "Contoso.Lib"), ("projectPath", "src/Lib/Lib.csproj"), ("sourceKind", "build-file"), ("surfaceKind", "package-config"), ("targetFramework", ""), ("packageIdProvenance", "declared"), ("packDependencyCount", "1"), ("packDependencies", "Contoso.Abstractions"), ("packDependencyUnresolvedCount", "1"), ("packDependencyEvidence", evidenceRows), ("packDependencyEvidenceCount", "2"), ("packDependencyCoverage", "partial"), ("version", "2.0.0"))),
                Fact("f-pp-abs", "PackageProduced", "src/Abstractions/Abstractions.csproj", "src/Abstractions/Abstractions.csproj", 4, "ProjectFileExtractor", "project-file/0.4.2", With(("dependencyGroup", "PackageProduced"), ("manifestKind", "csproj"), ("package", "Contoso.Abstractions"), ("packageName", "Contoso.Abstractions"), ("projectPath", "src/Abstractions/Abstractions.csproj"), ("sourceKind", "build-file"), ("surfaceKind", "package-config"), ("targetFramework", ""), ("packageIdProvenance", "declared"), ("version", "1.0.0"))),
                Fact("f-pp-ci", "PackageProduced", "src/Lib/Lib.csproj", ".github/workflows/release.yml", 12, "CiWorkflowExtractor", "ci-workflow/0.4.10", With(("generatorSha256", Sha64('d')), ("boundedInputSha256", Sha64('e')), ("dependencyGroup", "PackageProduced"), ("manifestKind", "github-workflow"), ("package", "Contoso.Lib"), ("packageName", "Contoso.Lib"), ("sourceKind", "ci-workflow"), ("surfaceKind", "package-config"), ("workflowPath", ".github/workflows/release.yml"), ("projectPath", "src/Lib/Lib.csproj"), ("packageIdProvenance", "declared-id"), ("packageIdSource", "PackageId"), ("packSignals", "ci-pack-step"))),
                Fact("f-pp-bad", "PackageProduced", "src/Bad/Bad.csproj", "src/Bad/Bad.csproj", 4, "ProjectFileExtractor", "project-file/0.4.2", With(("dependencyGroup", "PackageProduced"), ("manifestKind", "csproj"), ("package", "Contoso.Bad"), ("packageName", "Contoso.Bad"), ("projectPath", "src/Bad/Bad.csproj"), ("sourceKind", "build-file"), ("surfaceKind", "package-config"), ("targetFramework", ""), ("version", "1.0.0"), ("packDependencyCount", "many"))),
            };
            var scan = Path.Combine(Path.GetTempPath(), "ua-ging-scan-" + Guid.NewGuid().ToString("N")[..8]);
            var side = Path.Combine(Path.GetTempPath(), "ua-ging-side-" + Guid.NewGuid().ToString("N")[..8]);
            var ingestOut = Path.Combine(Path.GetTempPath(), "ua-ging-out-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(scan); Directory.CreateDirectory(side);
            File.WriteAllLines(Path.Combine(scan, "facts.ndjson"), facts);
            File.WriteAllText(Path.Combine(scan, "scan-manifest.json"), "{\"repoName\":\"ri\",\"remoteUrl\":\"https://example.invalid/org/ri.git\",\"commitSha\":\"c0ffee\",\"buildStatus\":\"Succeeded\",\"analysisLevel\":\"Level1SemanticAnalysis\",\"knownGaps\":[]}");
            File.WriteAllText(Path.Combine(side, "producer.json"), "{\"schemaVersion\":\"producer-evidence.v0\",\"source\":\"fixture-declared\",\"externalPackages\":[{\"packageId\":\"Newtonsoft.Json\"}],\"producers\":[]}");
            File.WriteAllText(Path.Combine(side, "ownership.json"), "{\"schemaVersion\":\"ownership.v0\",\"selfTeamId\":\"team-graph\",\"ownerships\":[{\"repo\":\"ri\",\"team\":\"team-graph\"}]}");
            File.WriteAllText(Path.Combine(side, "delta.json"), "{\"version\":\"package-delta.v1\",\"sourceRepo\":\"https://example.invalid/org/ri.git\",\"sourceCommitSha\":\"0000000000000000000000000000000000000000\",\"changes\":[{\"id\":\"d1\",\"packageName\":\"Contoso.Lib\",\"ecosystem\":\"nuget\",\"changeType\":\"updated\",\"oldVersion\":\"2.0.0\",\"newVersion\":\"2.1.0\"}]}");
            try
            {
                var errPrev = Console.Error;
                var sw = new System.IO.StringWriter();
                int rc;
                try { Console.SetError(sw); rc = Ingest.Run(new[] { scan }, ingestOut, Path.Combine(side, "producer.json"), Path.Combine(side, "ownership.json"), Path.Combine(side, "delta.json")); }
                finally { Console.SetError(errPrev); }
                if (rc != 0) throw new Exception($"ingest exited {rc}");
                var warn = sw.ToString();
                if (!warn.Contains("skipped producer claim for PackageProduced fact f-pp-bad in example.invalid/org/ri: malformed value for 'packDependencyCount'")) throw new Exception("a malformed claim value is a typed skip naming the fact: " + warn);

                var pe = Root(File.ReadAllText(Path.Combine(ingestOut, "input", "producer-evidence.v0.json")));
                var claims = pe.GetProperty("claims");
                if (claims.GetArrayLength() != 3) throw new Exception($"three well-formed claims expected (the malformed one dropped), got {claims.GetArrayLength()}");
                var libClaims = claims.EnumerateArray().Where(c => c.GetProperty("packageId").GetString() == "Contoso.Lib").ToList();
                var project = libClaims.Single(c => c.GetProperty("claimProvenance").GetString() == "project-declared");
                if (project.GetProperty("extractorVersion").GetString() != "project-file/0.4.2" || project.GetProperty("projectPath").GetString() != "src/Lib/Lib.csproj" || project.GetProperty("version").GetString() != "2.0.0") throw new Exception("identity fields ride from the fact");
                if (project.GetProperty("packDependencies")[0].GetString() != "Contoso.Abstractions") throw new Exception("the joined list is split into an array");
                if (project.GetProperty("packDependencyUnresolvedCount").GetInt32() != 1 || project.GetProperty("packDependencyEvidenceCount").GetInt32() != 2) throw new Exception("counts parse from the scanner's strings into integers");
                var rows = project.GetProperty("packDependencyEvidence");
                if (rows.GetArrayLength() != 2 || rows[0].GetProperty("Line").GetInt32() != 7 || rows[0].GetProperty("TargetProjectPath").GetString() != "src/Abstractions/Abstractions.csproj" || rows[0].GetProperty("PackageIdProvenance").GetString() != "declared" || rows[0].GetProperty("TargetStartLine").GetInt32() != 3) throw new Exception("evidence rows parse out of the JSON string under the scanner's own member names");
                if (rows[1].GetProperty("Line").GetInt32() != 9 || rows[1].TryGetProperty("PackageId", out _) || rows[1].TryGetProperty("TargetProjectPath", out _)) throw new Exception("an unattributed reference keeps its line and hash and names no package");
                var ci = libClaims.Single(c => c.GetProperty("claimProvenance").GetString() == "ci-defined");
                if (ci.GetProperty("workflowPath").GetString() != ".github/workflows/release.yml" || ci.GetProperty("packSignals").GetString() != "ci-pack-step" || ci.TryGetProperty("version", out _)) throw new Exception("the CI claim: workflow path, claim source, no version it did not resolve");
                if (!pe.GetProperty("producers").EnumerateArray().Any(p => p.GetProperty("packageId").GetString() == "Contoso.Bad")) throw new Exception("the malformed claim's producer ENTRY is unaffected — fusion never read the dropped value");

                var structure = Root(File.ReadAllText(Path.Combine(ingestOut, "input", "repo-structure.v0.json")));
                var repo = structure.GetProperty("repos")[0];
                if (repo.GetProperty("repo").GetString() != "example.invalid/org/ri") throw new Exception("structure keys by the same repo identity as every other channel: " + repo.GetProperty("repo").GetString());
                var projects = repo.GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("path").GetString()!, p => p.GetProperty("tfms").EnumerateArray().Select(t => t.GetString()!).ToList());
                if (!projects["src/Abstractions/Abstractions.csproj"].SequenceEqual(new[] { "net10.0", "net8.0" }) || !projects["src/Lib/Lib.csproj"].SequenceEqual(new[] { "net10.0" })) throw new Exception("per-project frameworks, ordinal: " + string.Join(" | ", projects.Select(k => k.Key + "=" + string.Join(",", k.Value))));
                if (repo.GetProperty("solutions")[0].GetString() != "RI.sln") throw new Exception("the solution inventory rides");

                var lockDoc = Root(File.ReadAllText(Path.Combine(ingestOut, "input", "lockfile-rows.v2.json")));
                var row = lockDoc.GetProperty("repos")[0].GetProperty("rows")[0];
                if (row.GetProperty("dependencyCount").GetInt32() != 1 || row.GetProperty("names").GetString() != "Newtonsoft.Json") throw new Exception("the lockfile entry's child count passes through");

                // and the graph over the REAL ingest output — the code that will produce it on an estate
                var g = Root(Emit(ingestOut));
                var lib = Producer(g, "Contoso.Lib");
                if (lib.GetProperty("packDependencyEvidence").GetProperty("status").GetString() != "partial") throw new Exception("one unattributed reference makes the producer partial");
                if (lib.GetProperty("provenances").EnumerateArray().Select(x => x.GetString()).ToList().SequenceEqual(new[] { "ci-defined", "project-declared" }) == false) throw new Exception("both claim classes recorded");
                var ri = RepoRow(g, "example.invalid/org/ri");
                if (ri.GetProperty("coverage").GetProperty("structure").GetString() != "evidenced") throw new Exception("structure evidenced through the real path");
                var coverageProjects = ri.GetProperty("coverage").GetProperty("closureCoverage").GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("path").GetString()!, p => p);
                var libProject = coverageProjects["src/Lib/Lib.csproj"];
                var abs = coverageProjects["src/Abstractions/Abstractions.csproj"];
                if (libProject.GetProperty("status").GetString() != "complete" || !libProject.GetProperty("covered").EnumerateArray().Select(x => x.GetString()).ToHashSet().SetEquals(new[] { "net10.0" })) throw new Exception("the project beside the lockfile is covered for the one framework the source has rows for");
                if (abs.GetProperty("status").GetString() != "partial" || abs.GetProperty("covered").GetArrayLength() != 0 || !abs.GetProperty("frameworks").EnumerateArray().Select(x => x.GetString()).ToHashSet().SetEquals(new[] { "net8.0", "net10.0" })) throw new Exception("its sibling, with no closure source, is partial — one project's closure is not the repository's");
                if (PackEdges(g).Count != 1) throw new Exception("the line-evidenced reference becomes one pack-dependency edge; the unattributed one becomes none");
                var impact = ReadImpact(g, "Contoso.Abstractions");
                if (!impact.Direct.Contains("example.invalid/org/ri")) throw new Exception("the lockfile row reads as a proven direct dependency");
            }
            finally { ForceDelete(scan); ForceDelete(side); ForceDelete(ingestOut); }
        });

        // ---- Modernization Kit #35 consumer review: every finding reproduced over a FRESH DISPOSABLE
        // copy of a committed fixture, in BOTH input orders. The committed evidence never changes to
        // make a case pass — the mutation lives in the copy, and the copy is deleted. ----
        // the copy: its input files reached as JsonNodes by name through the mutator; on request every
        // top-level array of ONE file is then reversed (the order control: the same evidence, the
        // other order). The document must not depend on which order the records arrived in.
        string Disposable(string fixture, Action<Func<string, JsonObject>> mutate, string reverseFile = "")
        {
            var dir = Path.Combine(Path.GetTempPath(), "ua-gkit-" + Guid.NewGuid().ToString("N")[..8]);
            CopyDir(Path.Combine(Dir(fixture), "input"), Path.Combine(dir, "input"));
            var paths = Directory.GetFiles(Path.Combine(dir, "input")).ToDictionary(p2 => Path.GetFileName(p2)!, p2 => p2, StringComparer.Ordinal); // every entry is a file: the name is never null
            var nodes = paths.ToDictionary(kv => kv.Key, kv => JsonNode.Parse(File.ReadAllText(kv.Value))!.AsObject(), StringComparer.Ordinal);
            mutate(name => nodes[name]);
            if (reverseFile.Length > 0)
                foreach (var kv in nodes[reverseFile].ToList())
                    if (kv.Value is JsonArray arr) { var items = arr.ToList(); arr.Clear(); items.Reverse(); foreach (var x in items) arr.Add(x); }
            foreach (var kv in paths) File.WriteAllText(kv.Value, nodes[kv.Key].ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return dir;
        }
        void BothOrders(string fixture, Action<Func<string, JsonObject>> mutate, string reverseFile, Action<JsonElement, JsonElement> assert)
        {
            var forward = Disposable(fixture, mutate); var reversed = Disposable(fixture, mutate, reverseFile);
            try { assert(Root(Emit(forward)), Root(Emit(reversed))); }
            finally { ForceDelete(forward); ForceDelete(reversed); }
        }
        static JsonElement Unknown(JsonElement g, string kind, string subject) =>
            g.GetProperty("unknowns").EnumerateArray().FirstOrDefault(u => u.GetProperty("kind").GetString() == kind && u.GetProperty("subject").GetString() == subject) is var u && u.ValueKind == JsonValueKind.Object
                ? u : throw new Exception($"no unknown {kind}@{subject} in the document");
        static void SameEvidence(JsonElement a, JsonElement b)
        {
            if (Val(a, "semanticDigest.value") != Val(b, "semanticDigest.value") || Neutral(a.GetRawText()) != Neutral(b.GetRawText())) throw new Exception("input order must not reach the evidence — the two orders differ");
        }
        static JsonNode CopyOf(string text) => JsonNode.Parse(text)!;

        // 1 — the pack aggregate over ONE producing project: contradictory evidence is never discarded,
        // and a CI claim that carries no reference evidence is a silent observation, not evidence
        Case("graph-review-1-partial-survives (a second project claim for ONE project that reads partial is not erased by the complete one — the project reads partial; both orders)", () =>
        {
            void Duplicate(JsonObject pe)
            {
                var claims = (JsonArray)pe["claims"]!;
                var second = claims.First(c => c!["packageId"]!.GetValue<string>() == "Contoso.Core" && c!["claimProvenance"]!.GetValue<string>() == "project-declared")!.DeepClone().AsObject();
                second["packDependencyCoverage"] = "partial"; second["packDependencyUnresolvedCount"] = 1;
                claims.Add(second);
            }
            BothOrders("F-graph-partial-evidence", f => Duplicate(f("producer-evidence.v0.json")), "producer-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    var core = Producer(g, "Contoso.Core");
                    var pack = core.GetProperty("packDependencyEvidence");
                    if (pack.GetProperty("status").GetString() != "partial" || pack.GetProperty("unresolvedCount").GetInt32() != 1 || pack.GetProperty("omittedCount").GetInt32() != 0)
                        throw new Exception($"a partial observation of the producing project must survive — got {pack.GetProperty("status").GetString()} / unresolved {pack.GetProperty("unresolvedCount").GetInt32()} / omitted {pack.GetProperty("omittedCount").GetInt32()}");
                    var own = core.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("packDependencyEvidence").GetProperty("status").GetString()!).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    if (!own.SequenceEqual(new[] { "evidenced-empty", "partial" })) throw new Exception("each claim keeps its OWN status: " + string.Join(",", own));
                    if (!Unknown(g, "pack-dependency-partial", "core/Contoso.Core").GetProperty("detail").GetString()!.Contains("1 reference(s)")) throw new Exception("the partial aggregate is named with its count");
                }
                SameEvidence(a, b);
            });
        });

        Case("graph-review-1-control-silent-ci (a CI claim naming the same project carries no reference evidence — it never degrades the complete project read; both orders)", () =>
        {
            void AddCi(JsonObject pe) => ((JsonArray)pe["claims"]!).Add(new JsonObject
            {
                ["repo"] = "core", ["packageId"] = "Contoso.Core", ["claimProvenance"] = "ci-defined", ["extractorVersion"] = "ci-workflow/0.4.10",
                ["projectPath"] = "src/Core/Core.csproj", ["workflowPath"] = ".github/workflows/release.yml", ["packageIdProvenance"] = "declared-id", ["packageIdSource"] = "PackageId", ["packSignals"] = "ci-pack-step",
            });
            BothOrders("F-graph-partial-evidence", f => AddCi(f("producer-evidence.v0.json")), "producer-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    var core = Producer(g, "Contoso.Core");
                    var pack = core.GetProperty("packDependencyEvidence");
                    if (pack.GetProperty("status").GetString() != "evidenced-empty" || pack.GetProperty("unresolvedCount").GetInt32() != 0 || pack.GetProperty("omittedCount").GetInt32() != 0)
                        throw new Exception($"a silent CI observation must not degrade the complete project read — got {pack.GetProperty("status").GetString()}");
                    var own = core.GetProperty("claims").EnumerateArray().Select(c => c.GetProperty("packDependencyEvidence").GetProperty("status").GetString()!).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    if (!own.SequenceEqual(new[] { "evidenced-empty", "unknown" })) throw new Exception("the CI claim's own silence stays visible in claims[]: " + string.Join(",", own));
                    if (g.GetProperty("unknowns").EnumerateArray().Any(u => u.GetProperty("kind").GetString()!.StartsWith("pack-dependency-", StringComparison.Ordinal) && u.GetProperty("subject").GetString() == "core/Contoso.Core")) throw new Exception("no pack-dependency unknown for a completely read project");
                }
                SameEvidence(a, b);
            });
        });

        // 2 — a project path is compared EXACTLY: a spelling that differs only in case is another
        // path everywhere (the aggregate, closure coverage, edge attribution). NuGet identity alone
        // stays case-insensitive.
        Case("graph-review-2-case-distinct-project-paths (src/core/Core.csproj beside src/Core/Core.csproj stays a second project in the aggregate and in closure coverage; the package id still folds onto one identity; both orders)", () =>
        {
            void DuplicateLower(JsonObject pe)
            {
                var claims = (JsonArray)pe["claims"]!;
                var lower = claims.First(c => c!["packageId"]!.GetValue<string>() == "Contoso.Core" && c!["claimProvenance"]!.GetValue<string>() == "project-declared")!.DeepClone().AsObject();
                lower["projectPath"] = "src/core/Core.csproj";      // the case-distinct path
                lower["packageId"] = "contoso.core";                // … while the package id still folds onto ONE identity
                lower["extractorVersion"] = "project-file/0.3.0";   // an older extractor: this claim is SILENT on references
                claims.Add(lower);
            }
            BothOrders("F-graph-partial-evidence", f => DuplicateLower(f("producer-evidence.v0.json")), "producer-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    if (g.GetProperty("packages").EnumerateArray().Count(p => string.Equals(p.GetProperty("packageId").GetString(), "contoso.core", StringComparison.OrdinalIgnoreCase)) != 1 || Package(g, "Contoso.Core").GetProperty("producers").GetArrayLength() != 1)
                        throw new Exception("case-insensitive NuGet identity is NOT changed: one node, one producer row");
                    var core = Producer(g, "Contoso.Core");
                    var paths = core.GetProperty("projectPaths").EnumerateArray().Select(x => x.GetString()).ToList();
                    if (core.GetProperty("claims").GetArrayLength() != 2 || !paths.SequenceEqual(new[] { "src/Core/Core.csproj", "src/core/Core.csproj" })) throw new Exception("both claims and both case-distinct paths stay visible: " + string.Join(",", paths));
                    var pack = core.GetProperty("packDependencyEvidence");
                    if (pack.GetProperty("status").GetString() != "unknown") throw new Exception($"a case-distinct path is its own project: the silent one leaves the producer unknown, never hidden inside the complete one — got {pack.GetProperty("status").GetString()}");
                    if (!Unknown(g, "pack-dependency-unevidenced", "core/Contoso.Core").GetProperty("detail").GetString()!.Contains("src/core/Core.csproj")) throw new Exception("the unknown names the case-distinct project");
                    var cc = RepoRow(g, "core").GetProperty("coverage").GetProperty("closureCoverage");
                    var rows = cc.GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("path").GetString()!, p => p.GetProperty("status").GetString()!);
                    if (cc.GetProperty("status").GetString() != "unknown" || rows["src/core/Core.csproj"] != "unknown" || rows["src/Core/Core.csproj"] != "partial" || rows["src/Orphan/Orphan.csproj"] != "partial")
                        throw new Exception("a producing project the inventory does not list is a project with unknown coverage: " + cc.GetProperty("status").GetString() + " " + string.Join(", ", rows.Select(k => k.Key + "=" + k.Value)));
                    var why = Unknown(g, "closure-coverage", "core").GetProperty("detail").GetString()!;
                    if (!why.Contains("src/core/Core.csproj")) throw new Exception("the coverage unknown names it");
                    if (!why.Contains("differs only in case from src/Core/Core.csproj")) throw new Exception("and says for a human reader that the spelling differs from an inventoried project only in case: " + why);
                }
                SameEvidence(a, b);
            });
        });

        Case("graph-review-2-edge-attribution-exact (a dependency's target project is stated only when exactly one producing project is named — a case-distinct second path leaves it unstated, never one of them by input order; both orders)", () =>
        {
            void DuplicateLower(JsonObject pe)
            {
                var claims = (JsonArray)pe["claims"]!;
                var lower = claims.First(c => c!["packageId"]!.GetValue<string>() == "Contoso.Infra" && c!["claimProvenance"]!.GetValue<string>() == "project-declared")!.DeepClone().AsObject();
                lower["projectPath"] = "src/infra/Infra.csproj";
                claims.Add(lower);
            }
            BothOrders("F-graph-multi-package", f => DuplicateLower(f("producer-evidence.v0.json")), "producer-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    var producer = Producer(g, "Contoso.Infra");
                    if (!producer.GetProperty("projectPaths").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "src/Infra/Infra.csproj", "src/infra/Infra.csproj" })) throw new Exception("both case-distinct paths stay visible");
                    // the list-sourced edge Text -> Infra names no target project of its own: it may take one only from an unambiguous producer
                    var unstated = g.GetProperty("dependencies").EnumerateArray().Where(e => e.GetProperty("relation").GetString() == "pack-dependency" && e.GetProperty("to").GetProperty("packageId").GetString() == "Contoso.Infra" && !e.GetProperty("evidence").TryGetProperty("targetProjectPath", out _)).ToList();
                    if (unstated.Count == 0) throw new Exception("the list-sourced pack dependency must exist");
                    if (unstated.Any(e => e.GetProperty("to").TryGetProperty("projectPath", out var tp) && tp.GetString() == "src/infra/Infra.csproj")) throw new Exception("a target project picked by input order is exactly what must not happen");
                }
                SameEvidence(a, b);
            });
        });

        // 3 — two scan-coverage records for ONE repository identity that disagree: the least favorable
        // is reported and every gap is kept, whatever spelling the record used and in either order
        Case("graph-review-3-coverage-contradiction (a complete record beside the gaps record of one repo — under its own spelling, a normalized alias or a declared mirror — reads gaps and keeps the gap; both orders)", () =>
        {
            foreach (var (spelling, mirror) in new[] { ("gappy", false), ("gappy/", false), ("gappy.git", false), ("https://gappy.git/", false), ("gappy-mirror", true) })
            {
                void Append(Func<string, JsonObject> f)
                {
                    ((JsonArray)f("package-evidence.v0.json")["scanCoverage"]!).Add(new JsonObject { ["repo"] = spelling, ["status"] = "complete" });
                    if (mirror) f("ownership.v0.json")["mirrors"] = new JsonArray(new JsonObject { ["canonical"] = "gappy", ["aliases"] = new JsonArray("gappy-mirror") });
                }
                BothOrders("F-graph-partial-evidence", Append, "package-evidence.v0.json", (a, b) =>
                {
                    foreach (var g in new[] { a, b })
                    {
                        var scan = RepoRow(g, "gappy").GetProperty("coverage");
                        if (scan.GetProperty("scan").GetString() != "gaps" || scan.GetProperty("scanGaps").GetInt32() != 1)
                            throw new Exception($"contradictory coverage ('{spelling}') must read the least favorable and keep the gap — got {scan.GetProperty("scan").GetString()} / {scan.GetProperty("scanGaps").GetInt32()}");
                        if (!Unknown(g, "scan-coverage", "gappy").GetProperty("detail").GetString()!.Contains("disagree")) throw new Exception($"the disagreement itself is named ('{spelling}')");
                        if (g.GetProperty("repos").EnumerateArray().Count(r => r.GetProperty("repo").GetString() == "gappy") != 1) throw new Exception("an alias never becomes a second repository");
                    }
                    SameEvidence(a, b);
                });
            }
        });

        Case("graph-review-3-control-identical-records (two identical coverage records are one record — never a doubled gap count, never a disagreement; both orders)", () =>
        {
            void Duplicate(Func<string, JsonObject> f)
            {
                var sc = (JsonArray)f("package-evidence.v0.json")["scanCoverage"]!;
                sc.Add(sc.First(c => c!["repo"]!.GetValue<string>() == "gappy")!.DeepClone());
                sc.Add(sc.First(c => c!["repo"]!.GetValue<string>() == "core")!.DeepClone());
            }
            BothOrders("F-graph-partial-evidence", Duplicate, "package-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    var gappy = RepoRow(g, "gappy").GetProperty("coverage");
                    if (gappy.GetProperty("scan").GetString() != "gaps" || gappy.GetProperty("scanGaps").GetInt32() != 1) throw new Exception("a repeated record is not a second gap");
                    if (Unknown(g, "scan-coverage", "gappy").GetProperty("detail").GetString()!.Contains("disagree")) throw new Exception("identical records do not disagree");
                    if (RepoRow(g, "core").GetProperty("coverage").GetProperty("scan").GetString() != "complete") throw new Exception("two complete records read complete");
                }
                SameEvidence(a, b);
            });
        });

        // the verification boundary: a digest block states HOW its value was computed. A value that
        // reproduces under other metadata verifies nothing — metadata-only changes, every member in turn
        Case("graph-review-4-digest-metadata (a digest whose value reproduces is NOT verified when its algorithm, canonicalization or domain is not the contract's — metadata-only changes; missing members and wrong values never verify)", () =>
        {
            var text = Emit(Dir("F-graph-multi-package"));
            if (!Graph.VerifyDigests(text)) throw new Exception("the emitted document verifies");
            foreach (var (block, member, value) in new (string, string, string)[]
            {
                ("digest", "algorithm", "sha512"), ("digest", "algorithm", "SHA-256"), ("digest", "canonicalization", "none"), ("digest", "canonicalization", "json-rfc8785-jcs "),
                ("digest", "digestDomain", Graph.SemanticDomain), ("semanticDigest", "algorithm", "sha3-256"), ("semanticDigest", "canonicalization", "RFC8785-JCS"), ("semanticDigest", "digestDomain", Graph.DigestDomain),
            })
            {
                var copy = CopyOf(text);
                copy[block]![member] = value;
                if (Graph.VerifyDigests(copy.ToJsonString())) throw new Exception($"{block}.{member} = '{value}' must never verify");
            }
            foreach (var (block, member) in new (string, string)[] { ("digest", "algorithm"), ("digest", "canonicalization"), ("digest", "digestDomain"), ("semanticDigest", "algorithm"), ("semanticDigest", "value") })
            {
                var copy = CopyOf(text);
                copy[block]!.AsObject().Remove(member);
                if (Graph.VerifyDigests(copy.ToJsonString())) throw new Exception($"{block} without {member} must never verify");
            }
            var swapped = CopyOf(text);
            swapped["digest"]!["value"] = Val(Root(text), "semanticDigest.value");
            if (Graph.VerifyDigests(swapped.ToJsonString())) throw new Exception("a value under the other block's name must never verify");
            if (!Graph.VerifyDigests(Emit(Dir("F-graph-multi-package")))) throw new Exception("and the untouched document still verifies after every refusal");
        });

        // what disagrees is a member, never only prose: a consumer holds an ambiguous producer without
        // parsing detail text. releaseUnits[] stays the planner's own observation beside it — it is
        // reported unchanged and is never read back as the version of a disputed producer
        Case("graph-review-5-ambiguous-dimension (a producer-ambiguous unknown says WHAT disagrees — version or publication status — as a member; no other kind carries it; releaseUnits stays the planner's observation, not a fallback)", () =>
        {
            var g = Root(Emit(Dir("F-graph-neg-ambiguous-producer")));
            var dims = g.GetProperty("unknowns").EnumerateArray().Where(u => u.GetProperty("kind").GetString() == "producer-ambiguous").ToDictionary(u => u.GetProperty("subject").GetString()!, u => u.GetProperty("dimension").GetString());
            if (dims.Count != 3 || dims.GetValueOrDefault("core/Contoso.Clash") != "version" || dims.GetValueOrDefault("core/Contoso.ScanClash") != "version" || dims.GetValueOrDefault("other/Contoso.PubClash") != "publication-status")
                throw new Exception("version / version / publication-status expected: " + string.Join(", ", dims.Select(k => k.Key + "=" + k.Value)));
            if (g.GetProperty("unknowns").EnumerateArray().Any(u => u.GetProperty("kind").GetString() != "producer-ambiguous" && u.TryGetProperty("dimension", out _))) throw new Exception("dimension belongs to producer-ambiguous alone");
            var real = Root(Emit(Dir("F-ci")));
            if (Unknown(real, "producer-ambiguous", "both/Contoso.Core").GetProperty("dimension").GetString() != "version") throw new Exception("the real scans' cross-lane disagreement is a version conflict");
            if (Producer(g, "Contoso.ScanClash").TryGetProperty("producedVersion", out _)) throw new Exception("the package row omits the disputed version");
            var plannerGroup = g.GetProperty("releaseUnits")[0].GetProperty("versioning").GetProperty("groups").EnumerateArray().Single(x => x.GetProperty("version").GetString() == "9.9.9");
            if (!plannerGroup.GetProperty("packages").EnumerateArray().Any(p => p.GetString() == "Contoso.ScanClash")) throw new Exception("the planner's own grouping is reported unchanged — fusion's row, not this contract's answer");
        });

        // the planner follow-up (tracked for planner review, NOT fixed here): on conflicting publication
        // status the plan's wave flips between ready and conditional with the row order. This pins the
        // GRAPH side only — unknown, structured, one identity in either order.
        Case("graph-review-6-planner-followup-graph-side (two producer rows of one package disagreeing on publication status: the graph reads unknown with a structured producer-ambiguous and one identity in both row orders)", () =>
        {
            void DuplicateC3(JsonObject pe)
            {
                var rows = (JsonArray)pe["producers"]!;
                var second = rows.First(p => p!["packageId"]!.GetValue<string>() == "Contoso.C3")!.DeepClone().AsObject();
                second["publicationStatus"] = "published";
                rows.Add(second);
            }
            BothOrders("F-graph-coordinated-release", f => DuplicateC3(f("producer-evidence.v0.json")), "producer-evidence.v0.json", (a, b) =>
            {
                foreach (var g in new[] { a, b })
                {
                    var pub = g.GetProperty("publication").EnumerateArray().Single(p => p.GetProperty("packageId").GetString() == "Contoso.C3");
                    if (pub.GetProperty("status").GetString() != "unknown" || Producer(g, "Contoso.C3").GetProperty("publicationStatus").GetString() != "unknown") throw new Exception("conflicting publication status reads unknown, never the last row's");
                    if (Unknown(g, "producer-ambiguous", "core/Contoso.C3").GetProperty("dimension").GetString() != "publication-status") throw new Exception("the conflict is structured");
                    if (Producer(g, "Contoso.C3").GetProperty("producedVersion").GetString() != "1.0.0") throw new Exception("the rows AGREE on version — it is not disputed");
                }
                SameEvidence(a, b);
            });
        });

        // Change only the relevant rows. Compare the full artifacts, not just a wave count.
        (string Plan, string Report) PlannerOutput(string fixture, Action<Func<string, JsonObject>> mutate, string? archivedRepo = null)
        {
            var dir = Disposable(fixture, mutate);
            try
            {
                if (archivedRepo is not null)
                    File.WriteAllText(Path.Combine(dir, "input", "archived.v0.json"),
                        JsonSerializer.Serialize(new { schemaVersion = "archived.v0", repos = new[] { archivedRepo } }));
                var plan = LoadEngine(dir).BuildPlan();
                return (Canonical.Write(plan), Report.Render(plan));
            }
            finally { ForceDelete(dir); }
        }
        Case("planner-U1-P (conflicting publication gates consumers; neither last row nor majority wins)", () =>
        {
            (string Plan, string Report) Run(params string?[] statuses) =>
                PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var rows = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    var original = rows.Single(r => (string?)r!["packageId"] == "Contoso.C3")!;
                    rows.Remove(original);
                    foreach (var status in statuses)
                    {
                        var row = original.DeepClone().AsObject();
                        if (status is null) row.Remove("publicationStatus"); else row["publicationStatus"] = status;
                        rows.Add(row);
                    }
                });
            foreach (var status in new[] { "published", "unpublished", "unknown" })
            {
                var single = Run(status);
                if (single != Run(status, status) || single != Run(null, status) || single != Run(status, null))
                    throw new Exception($"duplicate or absent status changed {status}");
                if (Root(single.Plan).GetProperty("waves")[1].GetProperty("status").GetString() != (status == "unpublished" ? "conditional" : "ready"))
                    throw new Exception($"single status changed: {status}");
            }
            var conflict = Run("published", "unpublished");
            if (conflict != Run("unpublished", "published") || conflict != Run("published", "unpublished", "published")
                || conflict != Run("unknown", "published") || conflict != Run("published", "unknown"))
                throw new Exception("publication conflict depends on vote order or count");
            var waves = Root(conflict.Plan).GetProperty("waves");
            if (waves[0].GetProperty("releaseUnits")[0].GetProperty("publicationStatus").GetProperty("Contoso.C3").GetString() != "unknown"
                || waves[1].GetProperty("status").GetString() != "conditional"
                || !waves[1].GetProperty("condition").GetString()!.Contains("conflicting publicationStatus claims for core/Contoso.C3")
                || !waves[1].GetProperty("prerequisites").EnumerateArray().Select(p => p.GetString()).SequenceEqual(new[]
                {
                    "core publishes Contoso.C1 >= 1.1.0 (stated, not verified live)",
                    "reconcile conflicting publicationStatus claims for core/Contoso.C3 in producer-evidence.v0 and verify publication"
                })
                || !conflict.Report.Contains("conflicting publicationStatus")) throw new Exception("disputed claim must block readiness without asserting unpublished");
        });
        Case("planner-U1-P-chain (a disputed alias blocks both hops, not an unrelated package)", () =>
        {
            foreach (var pkg in new[] { "Contoso.C3", "Contoso.C4" })
            {
                var result = PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var producers = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    foreach (var status in new[] { "published", "unpublished" })
                        producers.Add(new JsonObject { ["repo"] = "core.git", ["packageId"] = pkg, ["publicationStatus"] = status });
                    producers.Add(new JsonObject { ["repo"] = "app", ["packageId"] = "Contoso.App" });
                    var px = f("package-evidence.v0.json");
                    var fact = px["facts"]![0]!.DeepClone();
                    fact["repo"] = "client";
                    fact["packageId"] = "Contoso.App";
                    px["facts"]!.AsArray().Add(fact);
                    px["scanCoverage"]!.AsArray().Add(new JsonObject { ["repo"] = "client", ["status"] = "complete" });
                    f("ownership.v0.json")["ownerships"]!.AsArray().Add(new JsonObject { ["repo"] = "client", ["team"] = "team-graph" });
                });
                var waves = Root(result.Plan).GetProperty("waves");
                var client = waves.EnumerateArray().Single(w => w.GetProperty("releaseUnits").EnumerateArray().Any(u => u.GetProperty("repo").GetString() == "client"));
                // C3 is consumed; C4 is not, but the original C3 is still explicitly unpublished.
                if (client.GetProperty("status").GetString() != "conditional" ||
                    !client.GetProperty("condition").GetString()!.Contains(pkg == "Contoso.C3" ? "conflicting publicationStatus claims for core/Contoso.C3" : "awaiting publication of Contoso.C3"))
                    throw new Exception($"wrong inherited gate for {pkg}");
            }
        });
        Case("planner-U1-P-bridge (unscheduled evidence propagates without scheduling the intermediary)", () =>
        {
            foreach (var bridge in new[] { "owned", "unowned", "archived" })
            foreach (var status in new[] { "published", "unpublished", "conflict" })
            {
                var result = PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var producers = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    var c3 = producers.Single(r => (string?)r!["packageId"] == "Contoso.C3")!;
                    if (status == "published") c3["publicationStatus"] = "published";
                    if (status == "conflict")
                        producers.Add(new JsonObject { ["repo"] = "core", ["packageId"] = "Contoso.C3", ["publicationStatus"] = "published" });
                    producers.Add(new JsonObject { ["repo"] = "app", ["packageId"] = "Bridge", ["publicationStatus"] = "published" });
                    var px = f("package-evidence.v0.json");
                    var fact = px["facts"]![0]!.DeepClone();
                    fact["repo"] = "client";
                    fact["packageId"] = "Bridge";
                    fact["path"] = "client.csproj";
                    px["facts"]!.AsArray().Add(fact);
                    px["scanCoverage"]!.AsArray().Add(new JsonObject { ["repo"] = "client", ["status"] = "complete" });
                    var owners = f("ownership.v0.json")["ownerships"]!.AsArray();
                    if (bridge == "unowned") owners.Remove(owners.Single(r => (string?)r!["repo"] == "app"));
                    owners.Add(new JsonObject { ["repo"] = "client", ["team"] = "team-graph" });
                }, bridge == "archived" ? "app" : null);
                var plan = Root(result.Plan);
                var waves = plan.GetProperty("waves").EnumerateArray().ToArray();
                bool ContainsRepo(JsonElement wave, string repo) =>
                    wave.GetProperty("releaseUnits").EnumerateArray().Any(u => u.GetProperty("repo").GetString() == repo);
                var client = waves.Single(w => ContainsRepo(w, "client"));
                if (waves.Count(w => ContainsRepo(w, "app")) != (bridge == "owned" ? 1 : 0) ||
                    !plan.GetProperty("repos").EnumerateArray().Any(r => r.GetProperty("repo").GetString() == "app") ||
                    client.GetProperty("status").GetString() != (status == "published" ? "ready" : "conditional"))
                    throw new Exception($"wrong bridge membership or client status: {bridge}/{status}");
                if (status == "published") continue;
                var reason = status == "conflict" ? "conflicting publicationStatus claims for core/Contoso.C3" : "awaiting publication of Contoso.C3";
                if (!client.GetProperty("condition").GetString()!.Contains(reason) || !result.Report.Contains(reason))
                    throw new Exception($"lost root gate: {bridge}/{status}");
                var prerequisite = status == "conflict" ? "reconcile conflicting publicationStatus claims for core/Contoso.C3" : "core publishes Contoso.C3";
                var carrier = bridge == "owned" ? "app" : "client";
                var carryingWave = waves.Single(w => ContainsRepo(w, carrier));
                if (carryingWave.GetProperty("prerequisites").EnumerateArray().Count(p => p.GetString()!.StartsWith(prerequisite, StringComparison.Ordinal)) != 1 ||
                    !client.GetProperty("prerequisites").EnumerateArray().Any(p => p.GetString()!.StartsWith("app publishes Bridge", StringComparison.Ordinal)))
                    throw new Exception($"lost publication prerequisite: {bridge}/{status}");
            }
        });
        foreach (var scenario in new[] { "direct-release", "direct-rebuild", "two-gates", "sibling-advice", "depth", "rank" })
        Case($"planner-U1-P-bridge-{scenario}", () =>
        {
            foreach (var owned in new[] { false, true })
            {
                var bridge = scenario == "rank" ? "zeta" : "app";
                var result = PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var producers = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    var owners = f("ownership.v0.json")["ownerships"]!.AsArray();
                    owners.Remove(owners.Single(r => (string?)r!["repo"] == "app"));
                    var px = f("package-evidence.v0.json");
                    var facts = px["facts"]!.AsArray();
                    var sample = facts[0]!.DeepClone();
                    facts.Clear();
                    void Consume(string repo, string pkg)
                    {
                        var fact = sample.DeepClone();
                        fact["repo"] = repo;
                        fact["packageId"] = pkg;
                        fact["path"] = repo + ".csproj";
                        facts.Add(fact);
                    }
                    void Produce(string repo, string pkg, string status = "published") =>
                        producers.Add(new JsonObject { ["repo"] = repo, ["packageId"] = pkg, ["publicationStatus"] = status });
                    foreach (var repo in new[] { bridge, "client", "mid" })
                    {
                        if (repo == "mid" && scenario is not ("direct-rebuild" or "depth")) continue;
                        if (repo != bridge || owned) owners.Add(new JsonObject { ["repo"] = repo, ["team"] = "team-graph" });
                        if (repo != "app") px["scanCoverage"]!.AsArray().Add(new JsonObject { ["repo"] = repo, ["status"] = "complete" });
                    }
                    Produce(bridge, "Bridge");
                    Consume("client", "Bridge");
                    switch (scenario)
                    {
                        case "direct-rebuild":
                            Consume("mid", "Contoso.C1");
                            Produce("mid", "M1");
                            Produce("mid", "M2", "unpublished");
                            Consume(bridge, "M2");
                            Consume("client", "M1");
                            break;
                        case "depth":
                            Consume("mid", "Contoso.C3");
                            Produce("mid", "M1");
                            Consume(bridge, "M1");
                            break;
                        case "two-gates":
                            producers.Single(r => (string?)r!["packageId"] == "Contoso.C2")!["publicationStatus"] = "unpublished";
                            Consume(bridge, "Contoso.C2");
                            Consume("client", "Contoso.C3");
                            break;
                        case "sibling-advice":
                            producers.Single(r => (string?)r!["packageId"] == "Contoso.C3")!["publicationStatus"] = "published";
                            producers.Single(r => (string?)r!["packageId"] == "Contoso.C1")!["publicationStatus"] = "published";
                            Produce("core", "Contoso.C1", "unpublished");
                            Consume(bridge, "Contoso.C3");
                            break;
                        default:
                            Consume(bridge, "Contoso.C3");
                            if (scenario == "direct-release") Consume("client", "Contoso.C1");
                            break;
                    }
                });
                var waves = Root(result.Plan).GetProperty("waves").EnumerateArray().ToArray();
                var order = waves.Select(w => w.GetProperty("releaseUnits").EnumerateArray().Single().GetProperty("repo").GetString());
                var expectedOrder = new List<string> { "core" };
                if (scenario is "depth" or "direct-rebuild") expectedOrder.Add("mid");
                if (owned) expectedOrder.Add(bridge);
                expectedOrder.Add("client");
                if (!order.SequenceEqual(expectedOrder)) throw new Exception($"wrong scheduled path: {string.Join(",", order)}");
                var expected = new List<string>();
                if (scenario == "direct-release") expected.Add("core publishes Contoso.C1 >=");
                expected.Add(bridge + " publishes Bridge rebuilt");
                if (scenario == "direct-rebuild") expected.Add("mid publishes M1 rebuilt");
                if (!owned && scenario != "depth")
                    expected.Add(scenario switch
                    {
                        "direct-rebuild" => "mid publishes M2 (cite:",
                        "two-gates" => "core publishes Contoso.C2 (cite:",
                        "sibling-advice" => "reconcile conflicting publicationStatus claims for core/Contoso.C1",
                        _ => "core publishes Contoso.C3 (cite:"
                    });
                if (scenario == "two-gates") expected.Add("core publishes Contoso.C3 (cite:");
                var actual = waves[^1].GetProperty("prerequisites").EnumerateArray().Select(p => p.GetString()!).ToList();
                if (waves[^1].GetProperty("status").GetString() != (scenario == "sibling-advice" ? "ready" : "conditional") ||
                    actual.Count != expected.Count || !actual.Zip(expected).All(p => p.First.StartsWith(p.Second, StringComparison.Ordinal)))
                    throw new Exception($"owned={owned}: {string.Join("; ", actual)}");
            }
        });
        Case("planner-U1-P-sibling (a disputed target replaces the release prerequisite even without a direct target edge)", () =>
        {
            foreach (var disputed in new[] { false, true })
            {
                var result = PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var producers = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    producers.Single(r => (string?)r!["packageId"] == "Contoso.C3")!["publicationStatus"] = "published";
                    var target = producers.Single(r => (string?)r!["packageId"] == "Contoso.C1")!;
                    target["publicationStatus"] = "published";
                    if (disputed)
                    {
                        var other = target.DeepClone();
                        other["publicationStatus"] = "unpublished";
                        producers.Add(other);
                    }
                    var facts = f("package-evidence.v0.json")["facts"]!.AsArray();
                    foreach (var row in facts.Where(r => (string?)r!["packageId"] != "Contoso.C3").ToList()) facts.Remove(row);
                });
                var wave = Root(result.Plan).GetProperty("waves")[1];
                var expected = disputed ? "reconcile conflicting publicationStatus claims for core/Contoso.C1 in producer-evidence.v0 and verify publication"
                                        : "core publishes Contoso.C1 >= 1.1.0 (stated, not verified live)";
                if (wave.GetProperty("prerequisites").EnumerateArray().Single().GetString() != expected || !result.Report.Contains(expected))
                    throw new Exception("lost or misrepresented the target release prerequisite");
            }
        });
        Case("planner-U1-P-mixed (one conflict per identity; no ordinary publish for a disputed target or rebuild for a disputed sibling)", () =>
        {
            foreach (var disputed in new[] { "Contoso.C1", "Contoso.C3" })
            {
                var result = PlannerOutput("F-graph-coordinated-release", f =>
                {
                    var producers = f("producer-evidence.v0.json")["producers"]!.AsArray();
                    producers.Single(r => (string?)r!["packageId"] == "Contoso.C3")!["publicationStatus"] = "published";
                    foreach (var status in new[] { "published", "unpublished" })
                    {
                        producers.Add(new JsonObject { ["repo"] = "core", ["packageId"] = disputed, ["publicationStatus"] = status });
                        producers.Add(new JsonObject { ["repo"] = "app", ["packageId"] = "A", ["publicationStatus"] = status });
                    }
                    producers.Add(new JsonObject { ["repo"] = "app", ["packageId"] = "B", ["publicationStatus"] = "published" });
                    var px = f("package-evidence.v0.json");
                    void Consumer(string repo, params string[] packages)
                    {
                        foreach (var pkg in packages)
                        {
                            var fact = px["facts"]![0]!.DeepClone();
                            fact["repo"] = repo;
                            fact["packageId"] = pkg;
                            fact["path"] = pkg + ".csproj";
                            px["facts"]!.AsArray().Add(fact);
                        }
                        px["scanCoverage"]!.AsArray().Add(new JsonObject { ["repo"] = repo, ["status"] = "complete" });
                        f("ownership.v0.json")["ownerships"]!.AsArray().Add(new JsonObject { ["repo"] = repo, ["team"] = "team-graph" });
                    }
                    Consumer("other", disputed.ToLowerInvariant());
                    Consumer("client", "A", "B");
                });
                var waves = Root(result.Plan).GetProperty("waves");
                string[] Requirements(int i) => waves[i].GetProperty("prerequisites").EnumerateArray().Select(p => p.GetString()!).ToArray();
                var app = Requirements(1);
                if (app.Count(s => s.StartsWith("reconcile ", StringComparison.Ordinal)) != 1 ||
                    app.Any(s => s.StartsWith($"core publishes {disputed}", StringComparison.OrdinalIgnoreCase)) ||
                    !Requirements(2).Any(s => s.StartsWith("app publishes B rebuilt", StringComparison.Ordinal)))
                    throw new Exception($"incorrect mixed prerequisites for {disputed}");
            }
        });
        Case("planner-U1-C (complete cannot erase gaps; duplicates are idempotent; notes are informational)", () =>
        {
            (string Plan, string Report) Run(params string[] observations) =>
                PlannerOutput("F-graph-partial-evidence", f =>
                {
                    var rows = f("package-evidence.v0.json")["scanCoverage"]!.AsArray();
                    var original = rows.Single(r => (string?)r!["repo"] == "gappy")!;
                    rows.Remove(original);
                    foreach (var value in observations)
                    {
                        var row = original.DeepClone().AsObject();
                        if (value != "gaps") { row["status"] = "complete"; row.Remove("gaps"); }
                        if (value == "note") row["notes"] = new JsonArray("synthetic scan note");
                        if (value == "alias") row["repo"] = "gappy.git";
                        rows.Add(row);
                    }
                });
            var gaps = Run("gaps");
            var complete = Run("complete");
            if (gaps == complete || !gaps.Report.Contains("gappy coverage") || complete.Report.Contains("gappy coverage"))
                throw new Exception("coverage control did not discriminate");
            if (gaps != Run("gaps", "complete") || gaps != Run("complete", "gaps")
                || gaps != Run("gaps", "alias") || gaps != Run("alias", "gaps")
                || gaps != Run("gaps", "gaps") || complete != Run("complete", "complete"))
                throw new Exception("coverage detail depends on order or duplicate count");
            var noted = Run("note", "gaps");
            if (noted != Run("gaps", "note") || !noted.Plan.Contains("synthetic scan note") || !noted.Report.Contains("gappy coverage")
                || Run("note", "complete").Report.Contains("gappy coverage")) throw new Exception("notes lost or promoted to gaps");
        });

        // ---- the CLI contract (§2): --out bytes, sanitized identical, typed usage errors, exit 3 on
        // load errors, unknowns never a failure, unrecognized inputs listed and never read ----
        Case("graph-cli (--out bytes = stdout, no BOM, --sanitized identical; bare --out exit 1; load error exit 3; an unrecognized input is listed under otherInputs where export-campaign refuses; a malformed claim row is refused by the graph and by nothing else)", () =>
        {
            var exe = Environment.ProcessPath ?? throw new Exception("ProcessPath unavailable");
            var fixture = Dir("F-graph-multi-package");
            string Run(string[] argsx, out int code)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
                foreach (var a in argsx) psi.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(psi)!;
                var so = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(30000);
                code = p.ExitCode;
                return so;
            }
            var outFile = Path.Combine(Path.GetTempPath(), "ua-graph-out-" + Guid.NewGuid().ToString("N")[..8] + ".json");
            Run(new[] { "graph", fixture, "--out", outFile }, out var codeOut);
            var stdout = Run(new[] { "graph", fixture }, out var codePlain);
            if (codeOut != 0 || codePlain != 0) throw new Exception($"graph exited {codePlain}/{codeOut}");
            if (!File.ReadAllBytes(outFile).SequenceEqual(new System.Text.UTF8Encoding(false).GetBytes(stdout))) throw new Exception("--out file differs from stdout bytes");
            if (File.ReadAllBytes(outFile).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })) throw new Exception("--out file has a BOM");
            File.Delete(outFile);
            if (Run(new[] { "graph", fixture, "--sanitized" }, out var codeSan) != stdout || codeSan != 0) throw new Exception("--sanitized graph stdout differs from canonical");
            if (Main(new[] { "graph", fixture, "--out" }) != 1 || Main(new[] { "graph", fixture, "-o" }) != 1) throw new Exception("a bare trailing --out / -o must exit 1");
            var scratch = Path.Combine(Path.GetTempPath(), "ua-gcli-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                CopyDir(fixture, scratch);
                // an unrecognized file beside the inputs: a read-only report must not fail because a
                // feed file sits there — it is named, never read, and outside every guarantee
                var stray = Path.Combine(scratch, "input", "feed-versions.v1.json");
                File.WriteAllText(stray, "{\"schemaVersion\":\"feed-versions.v1\",\"feed\":{\"source\":\"operator-provided\"},\"packages\":[]}");
                var (canonical, rc) = Graph.Run(scratch);
                if (rc != 0 || canonical is null) throw new Exception($"graph must not refuse an unrecognized input (exited {rc})");
                var g = Root(canonical);
                if (!g.GetProperty("snapshot").GetProperty("otherInputs").EnumerateArray().Select(x => x.GetString()).ToHashSet().SetEquals(new[] { "feed-versions.v1.json" })) throw new Exception("the stray file is listed under otherInputs");
                if (g.GetProperty("snapshot").GetProperty("inputSha256").TryGetProperty("feed-versions.v1.json", out _)) throw new Exception("an unrecognized input is never hashed into the snapshot");
                File.WriteAllText(stray, "{\"schemaVersion\":\"feed-versions.v1\",\"feed\":{\"source\":\"operator-provided\"},\"packages\":[{\"packageId\":\"x\"}]}"); // bytes change …
                if (Val(Root(Graph.Run(scratch).canonical!), "semanticDigest.value") != Val(g, "semanticDigest.value")) throw new Exception("… and the evidence does not");
                if (Main(new[] { "export-campaign", scratch, "--out", Path.Combine(Path.GetTempPath(), "ua-gcli-ec-" + Guid.NewGuid().ToString("N")[..8]) }) != 3) throw new Exception("export-campaign REFUSES the same directory — the contrast the contract names (SPEC-025 §3)");

                // a malformed claims[] row: refused by the graph (its one reader), by nothing else
                var claimsScratch = Path.Combine(Path.GetTempPath(), "ua-gcli2-" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    CopyDir(fixture, claimsScratch);
                    var node = JsonNode.Parse(File.ReadAllText(Path.Combine(claimsScratch, "input", "producer-evidence.v0.json")))!;
                    node["claims"]![0]!["claimProvenance"] = "operator-declared";
                    File.WriteAllText(Path.Combine(claimsScratch, "input", "producer-evidence.v0.json"), node.ToJsonString());
                    var (bad, rcBad) = Graph.Run(claimsScratch);
                    if (rcBad != 3 || bad is not null) throw new Exception($"an unknown claim class is a typed load error for the graph (exited {rcBad})");
                    if (Main(new[] { "plan", claimsScratch, "--out", Path.Combine(claimsScratch, "plan.json") }) != 0) throw new Exception("the planner never reads a claim — a plan still loads");
                }
                finally { ForceDelete(claimsScratch); }

                var noSuch = Path.Combine(scratch, "input", "producer-evidence.v0.json");
                File.Delete(noSuch);
                if (Main(new[] { "graph", scratch }) != 3) throw new Exception("a missing input is a load error: exit 3");
            }
            finally { ForceDelete(scratch); }
        });
    }

    static string CanonicalJson(JsonElement e) => Rewrite(e).ToString();
    static JsonNode Rewrite(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var p in e.EnumerateObject()) obj[p.Name] = Rewrite(p.Value);
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                var items = e.EnumerateArray().ToList();
                items.Reverse(); // deterministic shuffle stand-in
                foreach (var i in items) arr.Add(Rewrite(i));
                return arr;
            }
            default: return JsonNode.Parse(e.GetRawText())!;
        }
    }

    static void DumpDiff(string golden, string actual)
    {
        var g = golden.Split('\n'); var a = actual.Split('\n');
        int shown = 0;
        for (int i = 0; i < Math.Max(g.Length, a.Length) && shown < 12; i++)
        {
            var gl = i < g.Length ? g[i] : "<missing>";
            var al = i < a.Length ? a[i] : "<missing>";
            if (gl != al) { Console.WriteLine($"  line {i + 1}:\n    golden: {gl.TrimEnd()}\n    actual: {al.TrimEnd()}"); shown++; }
        }
        if (shown == 0 && golden != actual) Console.WriteLine("  (length/trailing-byte difference)");
    }

    // The synthetic legacy estate for the legacy-consumer cases above: .NET Framework
    // consumers (net472, net48, net45 — one per TFM evidence channel, including the long
    // NuGet lockfile spelling), a net472;net8.0 multi-target repo, modern positive controls,
    // a repo with no TFM evidence, and pins sitting exactly at their ceiling. Every package
    // id is synthetic: modern-only assets, legacy-only assets, a netstandard mix, an "any"
    // package, a stub with no probed evidence, and two packages probed for real.
    private sealed record LegacyEstate(string Fixture, string Repos, string Cache, string PegsExclusion, string PegsFloor);

    private static LegacyEstate BuildLegacyEstate(string root)
    {
        var fixture = Path.Combine(root, "fixture"); var repos = Path.Combine(root, "repos");
        var cache = Path.Combine(root, "cache"); var feed = Path.Combine(root, "feed");
        foreach (var dir in new[] { Path.Combine(fixture, "input"), repos, cache, feed }) Directory.CreateDirectory(dir);
        var facts = new List<string>(); var frameworks = new List<string>();
        void Fact(string repo, string pkg, string version, string? tfm, string path, int line, string format = "packagereference", string source = "Project") =>
            facts.Add($"{{\"repo\":\"{repo}\",\"packageId\":\"{pkg}\",\"declaredConstraint\":\"{version}\",\"format\":\"{format}\",\"constraintSource\":\"{source}\",\"tfm\":{(tfm is null ? "null" : "\"" + tfm + "\"")},\"line\":{line},\"path\":\"{path}\",\"projects\":[],\"commitSha\":\"x\"}}");
        // a csproj whose references sit one per line from line 6; a packages.config whose entries sit from line 3
        string[] Csproj(string tfm, params (string Pkg, string Version)[] refs) =>
        [
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <PropertyGroup>", $"    <TargetFramework>{tfm}</TargetFramework>", "  </PropertyGroup>", "  <ItemGroup>",
            .. refs.Select(r => $"    <PackageReference Include=\"{r.Pkg}\" Version=\"{r.Version}\" />"),
            "  </ItemGroup>", "</Project>", "",
        ];
        string[] PackagesConfig(params (string Pkg, string Version)[] refs) =>
        [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>", "<packages>",
            .. refs.Select(r => $"  <package id=\"{r.Pkg}\" version=\"{r.Version}\" targetFramework=\"net472\" />"),
            "</packages>", "",
        ];
        void CsprojRepo(string repo, string file, string tfm, string? factTfm, params (string Pkg, string Version)[] refs)
        {
            var dir = Path.Combine(repos, repo, "src"); Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, file), Csproj(tfm, refs));
            for (var i = 0; i < refs.Length; i++) Fact(repo, refs[i].Pkg, refs[i].Version, factTfm, "src/" + file, 6 + i);
        }
        void PackagesConfigRepo(string repo, string? factTfm, params (string Pkg, string Version)[] refs)
        {
            var dir = Path.Combine(repos, repo, "src"); Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "packages.config"), PackagesConfig(refs));
            for (var i = 0; i < refs.Length; i++) Fact(repo, refs[i].Pkg, refs[i].Version, factTfm, "src/packages.config", 3 + i, "packages.config", "packages.config");
        }
        // (1) legacy472 — the TFM through the repo-frameworks channel; the modern-only package is pinned in a csproj AND in a packages.config
        CsprojRepo("legacy472", "Lib.csproj", "net472", null,
            ("Contoso.Modern", "13.0.1"), ("Contoso.Probed", "13.0.1"), ("Contoso.Cross", "1.0.0"), ("Contoso.Legacy", "1.1.0"), ("Contoso.Any", "0.9.0"), ("Contoso.Newer", "0.9.0"));
        PackagesConfigRepo("legacy472", null, ("Contoso.Modern", "13.0.1"), ("Contoso.Legacy", "1.1.0"));
        frameworks.Add("{\"repo\":\"legacy472\",\"tfms\":[\"net472\"]}");
        // (2) legacy48 — the fact's own tfm (the real legacy scan shape: packages.config facts carry the target framework)
        PackagesConfigRepo("legacy48", "net48", ("Contoso.Modern", "13.0.1"), ("Contoso.Cross", "2.0.0"));
        // (3) legacy45 — below the netstandard2.0 threshold (4.6.1)
        CsprojRepo("legacy45", "Legacy.csproj", "net45", null, ("Contoso.Cross", "1.0.0"), ("Contoso.Legacy", "1.1.0"));
        frameworks.Add("{\"repo\":\"legacy45\",\"tfms\":[\"net45\"]}");
        // (4) multi — net472;net8.0
        CsprojRepo("multi", "Worker.csproj", "net472;net8.0", null, ("Contoso.Modern", "13.0.1"), ("Contoso.Cross", "2.0.0"));
        frameworks.Add("{\"repo\":\"multi\",\"tfms\":[\"net472\",\"net8.0\"]}");
        // (5)(6) the modern positive controls
        CsprojRepo("modern8", "App.csproj", "net8.0", "net8.0", ("Contoso.Modern", "13.0.1"));
        CsprojRepo("modern10", "App.csproj", "net10.0", "net10.0", ("Contoso.Modern", "15.0.3"));
        // (7) unknown — no TFM evidence on any channel
        CsprojRepo("unknown", "App.csproj", "net9.0", null, ("Contoso.Modern", "13.0.1"));
        // (8) lockfile48 — the TFM only through the lockfile channel, in the long NuGet spelling
        CsprojRepo("lockfile48", "Api.csproj", "net48", null, ("Contoso.Modern", "13.0.1"), ("Contoso.Legacy", "1.1.0"));
        // (9) pins48 — two pins sitting exactly at their ceiling
        CsprojRepo("pins48", "Pins.csproj", "net48", "net48", ("Contoso.Newer", "1.0.0"), ("Contoso.Legacy", "2.0.0"));
        // every checkout is a git repository at a commit, its origin names it, and its rows state that commit:
        // ua update binds a checkout before it derives an edit, and binds it again before it writes
        var heads = new Dictionary<string, string>();
        foreach (var checkout in Directory.GetDirectories(repos))
        {
            Push.Git(checkout, "init -q .", out _, out _);
            Push.Git(checkout, "config user.email ua@test", out _, out _);
            Push.Git(checkout, "config user.name ua-selftest", out _, out _);
            Push.Git(checkout, "add -A", out _, out _);
            Push.Git(checkout, "-c user.email=ua@test -c user.name=ua commit -qm base", out _, out _);
            Push.Git(checkout, $"remote add origin \"{Path.Combine(root, "remotes", Path.GetFileName(checkout))}\"", out _, out _);
            Push.Git(checkout, "rev-parse HEAD", out var head, out _);
            heads[Path.GetFileName(checkout)] = head.Trim();
        }
        for (var i = 0; i < facts.Count; i++)
        {
            var repoOf = System.Text.RegularExpressions.Regex.Match(facts[i], "^\\{\"repo\":\"([^\"]+)\"").Groups[1].Value;
            facts[i] = facts[i].Replace("\"commitSha\":\"x\"", $"\"commitSha\":\"{heads[repoOf]}\"", StringComparison.Ordinal);
        }
        File.WriteAllText(Path.Combine(fixture, "input", "package-evidence.v0.json"),
            "{\"schemaVersion\":\"package-evidence.v0\",\"source\":\"selftest\",\"facts\":[" + string.Join(",", facts) + "]}");
        File.WriteAllText(Path.Combine(fixture, "input", "repo-frameworks.v0.json"),
            "{\"schemaVersion\":\"repo-frameworks.v0\",\"repos\":[" + string.Join(",", frameworks) + "]}");
        File.WriteAllText(Path.Combine(fixture, "input", "lockfile-rows.v2.json"),
            "{\"schemaVersion\":\"lockfile-rows.v2\",\"repos\":[{\"repo\":\"lockfile48\",\"rows\":[{\"packageId\":\"Contoso.Modern\",\"type\":\"direct\",\"version\":\"13.0.1\",\"tfm\":\".NETFramework,Version=v4.8\",\"lockfile\":\"src/Api/packages.lock.json\"}]}]}");
        // the cache: hand-written records (the onboarding shape)...
        CompatCacheFile Entry(string id, params (string Version, string Tfms)[] versions) => new()
        {
            Id = id,
            TotalVersionsAvailable = versions.Length,
            AllVersionsSimple = versions.Select(v => v.Version).ToList(),
            Versions = versions.Select(v => new CompatVersion { Version = v.Version, TargetFrameworks = v.Tfms.Length == 0 ? [] : v.Tfms.Split('|').ToList() }).ToList(),
        };
        foreach (var entry in new[]
        {
            Entry("Contoso.Modern", ("13.0.2", "net8.0"), ("15.0.4", "net10.0")),
            Entry("Contoso.Legacy", ("1.2.0", "net40|net45"), ("2.0.0", "net472|net48")),
            Entry("Contoso.Cross", ("1.0.0", "netstandard2.0"), ("2.0.0", "netstandard2.1"), ("3.0.0", "net462|netstandard2.0|net8.0")),
            Entry("Contoso.Newer", ("1.0.0", "net48")),
            Entry("Contoso.Any", ("1.0.0", "any")),
            Entry("Contoso.Stub", ("1.0.0", ""), ("1.1.0", "")),
            Entry("Contoso.Mangled", ("1.0.0", "net,Version=v8.0")), // the string an older build stored for a comma-spelled asset group
        })
            File.WriteAllText(CompatCache.CachePath(cache, entry.Id), JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
        // ...plus two packages probed for REAL from synthetic .nupkg files: modern-only assets, and legacy-only assets
        foreach (var (file, tfms) in new[]
        {
            ("contoso.probed.13.0.2.nupkg", new[] { "net8.0" }),
            ("contoso.probed.15.0.4.nupkg", new[] { "net10.0" }),
            ("contoso.framework.1.0.0.nupkg", new[] { "net40" }),
            ("contoso.framework.2.0.0.nupkg", new[] { "net45", "net472" }),
        })
        {
            using var zip = System.IO.Compression.ZipFile.Open(Path.Combine(feed, file), System.IO.Compression.ZipArchiveMode.Create);
            foreach (var tfm in tfms) zip.CreateEntry($"lib/{tfm}/lib.dll");
        }
        if (CompatCache.ProbeFolder(feed, cache, null) != 0) throw new Exception("the synthetic legacy feed did not probe");
        var pegsExclusion = Path.Combine(root, "pegs-exclusion.json"); var pegsFloor = Path.Combine(root, "pegs-floor.json");
        File.WriteAllText(pegsExclusion, "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[ {\"packageName\":\"Contoso.Legacy\",\"kind\":\"maxExclusive\",\"version\":\"2.0.0\"}, {\"packageName\":\"Contoso.Any\",\"kind\":\"exact\",\"version\":\"1.0.0\"} ]}");
        File.WriteAllText(pegsFloor, "{\"schemaVersion\":\"pegs.v0\",\"pegs\":[ {\"packageName\":\"Contoso.Legacy\",\"kind\":\"forceMax\",\"version\":\"2.0.0\"} ]}");
        return new LegacyEstate(fixture, repos, cache, pegsExclusion, pegsFloor);
    }


    // the hermetic fake feed: routes canned responses by URL suffix, records nothing outside
    private sealed class FakeFeedHandler : System.Net.Http.HttpMessageHandler
    {
        public Func<string, (int Status, byte[] Body)> Responder = _ => (404, []);
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            var (status, body) = Responder(url);
            var response = new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new System.Net.Http.ByteArrayContent(body) };
            return Task.FromResult(response);
        }
    }
}
