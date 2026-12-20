using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UpgradeAuthority;

// dependency-graph v0 (docs/contracts/ua-dependency-graph-v0.md): the read-only evidence export for
// deferral-impact consumers. It writes what the planner, registry and drift ALREADY read, as typed
// records — the producer→consumer edges the planner builds in memory and never emits. Three questions
// stay in three arrays so one can never be read as another: dependencies (directional),
// buildMembership (build-boundary evidence), publication (release evidence). Unknown is an answer
// everywhere: nothing here is inferred, and an absent edge is never evidence of independence.
//
// What this file may not do: change the planner. It reads the engine through read-only views and
// consults the planner's own proof gate (Engine.RowIsProvable) rather than a second copy of it. Where
// the planner's rules are MORE permissive than this contract — the planner takes the presence of a
// lockfile as a complete closure, §4 requires per-project coverage before a negative conclusion — the
// graph states the stricter fact and the planner is unchanged; releaseUnits[] reports its assumption.
public static class Graph
{
    public const string SchemaVersion = "dependency-graph.v0";
    public const string DigestDomain = "io.ua.dependency-graph.v0";
    public const string SemanticDomain = "io.ua.dependency-graph.v0/semantic";

    // ---- entry: returns (canonical, rc). rc != 0 → canonical null, message already printed. ----
    public static (string? canonical, int rc) Run(string fixtureDir)
    {
        Engine engine;
        try { engine = Program.LoadEngine(fixtureDir); } // delta.json is a loader precondition only; the graph never plans
        catch (UaException ex) { Console.Error.WriteLine(ex.Message); return (null, 3); }
        string canonical;
        try { canonical = Write(Build(engine, fixtureDir)); }
        catch (UaException ex) { Console.Error.WriteLine(ex.Message); return (null, 3); }
        return (canonical, 0);
    }

    // ---- the document as an ordered structure: object = members in emit order, array = items in
    // semantic order. Scalars are string / int / bool — no float exists anywhere in the document. ----
    internal sealed class GObj : List<(string Key, object Value)>
    {
        public GObj() { }
        public GObj(IEnumerable<(string Key, object Value)> items) : base(items) { }
        public void Set(string key, object value) => Add((key, value));
        public void Opt(string key, object? value) { if (value is not null) Add((key, value)); } // an optional member is OMITTED when absent — never null, never a placeholder
    }
    internal sealed class GArr : List<object>
    {
        public GArr() { }
        public GArr(IEnumerable<object> items) : base(items) { }
        public GArr Strs(IEnumerable<string> items) { foreach (var s in items) Add(s); return this; }
    }

    // ---- house display form: 2-space indent, fully expanded, LF, trailing newline, fixed key order,
    // minimal string escaping — byte-for-byte what JSON.stringify(document, null, 2) + "\n" produces,
    // the form tools/validate-fixtures.mjs checks every golden against. ----
    internal static string Write(GObj doc)
    {
        var sb = new StringBuilder();
        AppendValue(doc, sb, 0);
        sb.Append('\n');
        return sb.ToString();
    }

    static void AppendValue(object v, StringBuilder sb, int depth)
    {
        switch (v)
        {
            case string s: Q(s, sb); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); break;
            case GArr { Count: 0 }: sb.Append("[]"); break;
            case GArr arr:
                sb.Append("[\n");
                for (int i = 0; i < arr.Count; i++) { Pad(sb, depth + 1); AppendValue(arr[i], sb, depth + 1); sb.Append(i < arr.Count - 1 ? "," : "").Append('\n'); }
                Pad(sb, depth); sb.Append(']');
                break;
            case GObj { Count: 0 }: sb.Append("{}"); break;
            case GObj obj:
                sb.Append("{\n");
                for (int i = 0; i < obj.Count; i++) { Pad(sb, depth + 1); Q(obj[i].Key, sb); sb.Append(": "); AppendValue(obj[i].Value, sb, depth + 1); sb.Append(i < obj.Count - 1 ? "," : "").Append('\n'); }
                Pad(sb, depth); sb.Append('}');
                break;
            default:
                throw new UaException($"internal error: graph writer met an out-of-scope node ({v?.GetType().Name}) — the document carries strings, integers, booleans, arrays and objects only");
        }
    }

    static void Pad(StringBuilder sb, int depth) { for (int i = 0; i < depth * 2; i++) sb.Append(' '); }

    // minimal escaping, the Canonical.Str table: ", \ and the short escapes; other control characters
    // as \u00xx; everything else literal
    static void Q(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }

    // ---- RFC 8785 (JCS), scoped exactly like Packet.Jcs: strings, integers, booleans, arrays,
    // objects — NO floats. Its own writer over its own node types: the HACP packet serializer stays
    // untouched, and a packet node can never reach the graph or the reverse. ----
    internal static string Jcs(object node)
    {
        var sb = new StringBuilder();
        JcsWrite(node, sb, "$");
        return sb.ToString();
    }

    // the path rides every failure: an out-of-scope node is a builder bug, and its location is the fix
    static void JcsWrite(object node, StringBuilder sb, string path)
    {
        switch (node)
        {
            case string s: JcsString(s, sb); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); break; // integers serialize as-is; no ES6 double formatting exists in scope
            case GArr arr:
                sb.Append('[');
                for (int i = 0; i < arr.Count; i++) { if (i > 0) sb.Append(','); JcsWrite(arr[i], sb, path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]"); }
                sb.Append(']');
                break;
            case GObj obj:
                // JCS §3.2.3: members sorted by key in UTF-16 code-unit order
                sb.Append('{');
                bool first = true;
                foreach (var kv in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    JcsString(kv.Key, sb);
                    sb.Append(':');
                    JcsWrite(kv.Value, sb, path + "." + kv.Key);
                }
                sb.Append('}');
                break;
            default:
                throw new UaException($"internal error: graph JCS serializer met an out-of-scope node ({node?.GetType().Name}) at {path} — the document carries strings, integers, booleans, arrays and objects only");
        }
    }

    // JCS §3.2.2.2: escape " and \; the short escapes \b \t \n \f \r; other control characters as
    // \u00xx; everything else literal — no \u escaping of non-ASCII
    static void JcsString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }

    static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant(); // the contract's value pattern is lowercase hex
    static readonly Regex Sha256Rx = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    // the evidence and nothing else: scope (when present) and the seven semantic arrays, in schema order
    static readonly string[] SemanticKeys = { "scope", "repos", "packages", "dependencies", "buildMembership", "publication", "releaseUnits", "unknowns" };
    static GObj SemanticRecord(GObj doc)
    {
        var r = new GObj();
        foreach (var k in SemanticKeys) foreach (var kv in doc) if (kv.Key == k) r.Add(kv);
        return r;
    }
    static GObj Envelope(string domain, object record) { var e = new GObj(); e.Set("domain", domain); e.Set("record", record); return e; }

    // semanticDigest — the identity of the EVIDENCE: sha256 of the JCS serialization of
    // {"domain":…/semantic,"record":{scope, repos, packages, dependencies, buildMembership, publication, releaseUnits, unknowns}}
    internal static string SemanticDigestOf(GObj doc) => Sha(Jcs(Envelope(SemanticDomain, SemanticRecord(doc))));

    // digest — the identity of THIS DOCUMENT: the same envelope over the document minus digest and
    // semanticDigest, so it covers the evidence, the raw snapshot and the generator
    internal static string DocumentDigestOf(GObj doc)
    {
        var record = new GObj();
        foreach (var kv in doc) if (kv.Key != "digest" && kv.Key != "semanticDigest") record.Add(kv);
        return Sha(Jcs(Envelope(DigestDomain, record)));
    }

    public static string Generator() =>
        typeof(Graph).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Graph).Assembly.GetName().Version?.ToString() ?? "unknown";

    // ---- independent round-trip verification: parses EMITTED text through System.Text.Json (a
    // second parse+JCS path, not the builder's structure) and recomputes both digests.
    // The verification boundary checks the whole digest block, not only its value: a block STATES
    // how its value was computed — algorithm, canonicalization, domain — and each must be the
    // contract's constant for that block. A value that reproduces under other metadata verifies
    // nothing (sha512 named, a foreign domain, a domain swapped between the two blocks). The schema
    // pins the same three as constants; this is the complement that does not trust the document. ----
    public const string DigestAlgorithm = "sha256";
    public const string DigestCanonicalization = "json-rfc8785-jcs";

    public static bool VerifyDigests(string emitted) => VerifyDigests(emitted, out _);

    public static bool VerifyDigests(string emitted, out string? why)
    {
        try
        {
            using var doc = JsonDocument.Parse(emitted);
            var root = doc.RootElement;
            var whole = new GObj();
            foreach (var prop in root.EnumerateObject()) if (prop.Name != "digest" && prop.Name != "semanticDigest") whole.Add((prop.Name, JsonToNode(prop.Value)));
            var semantic = SemanticRecord(whole);
            return DigestBlockIs(root.GetProperty("digest"), DigestDomain, Sha(Jcs(Envelope(DigestDomain, whole))), "digest", out why)
                && DigestBlockIs(root.GetProperty("semanticDigest"), SemanticDomain, Sha(Jcs(Envelope(SemanticDomain, semantic))), "semanticDigest", out why);
        }
        catch (Exception ex) when (ex is JsonException or UaException or InvalidOperationException or KeyNotFoundException)
        { why = ex.Message; return false; } // malformed shapes NEVER verify — never a crash, never a false pass
    }

    // one digest block against the contract: metadata first, then the value recomputed by the caller
    static bool DigestBlockIs(JsonElement block, string domain, string recomputed, string name, out string? why)
    {
        why = null;
        string Member(string member)
        {
            if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty(member, out var v) || v.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException($"{name}.{member} is missing or is not a string");
            return v.GetString()!;
        }
        if (Member("algorithm") != DigestAlgorithm) why = $"{name}.algorithm is not {DigestAlgorithm}";
        else if (Member("canonicalization") != DigestCanonicalization) why = $"{name}.canonicalization is not {DigestCanonicalization}";
        else if (Member("digestDomain") != domain) why = $"{name}.digestDomain is not {domain}";
        else if (!Sha256Rx.IsMatch(Member("value"))) why = $"{name}.value is not a sha256 digest";
        else if (block.GetProperty("value").GetString() != recomputed) why = $"{name}.value does not reproduce";
        return why is null;
    }

    static object JsonToNode(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.TryGetInt32(out var i) ? i : throw new UaException("internal error: non-integral number in a graph (out of JCS scope)"),
        JsonValueKind.Array => (object)new GArr(e.EnumerateArray().Select(JsonToNode).ToList()),
        JsonValueKind.Object => (object)new GObj(e.EnumerateObject().Select(p => (p.Name, JsonToNode(p.Value))).ToList()),
        _ => throw new UaException("internal error: unexpected JSON kind in a graph"),
    };

    // The golden comparison: a golden was written by ONE build, so its generator — and with it both
    // digest values — are that build's. Under another build the SAME document has another generator
    // and other digests. This re-anchors a golden to the generator at hand: the evidence must already
    // be byte-identical, only the three build-dependent values move.
    public static string Reanchor(string goldenText, string generator)
    {
        using var doc = JsonDocument.Parse(goldenText);
        var whole = new GObj();
        foreach (var prop in doc.RootElement.EnumerateObject()) if (prop.Name != "digest" && prop.Name != "semanticDigest") whole.Add((prop.Name, JsonToNode(prop.Value)));
        for (int i = 0; i < whole.Count; i++) if (whole[i].Key == "generator") whole[i] = ("generator", generator);
        // reassembled in the contract's key order (the golden's own), with both digests recomputed
        var re = new GObj();
        re.Add(whole.First(kv => kv.Key == "schemaVersion"));
        re.Set("digest", new GObj());
        re.Set("semanticDigest", new GObj());
        foreach (var kv in whole) if (kv.Key != "schemaVersion") re.Add(kv);
        re[1] = ("digest", DigestRow(DigestDomain, DocumentDigestOf(re)));
        re[2] = ("semanticDigest", DigestRow(SemanticDomain, SemanticDigestOf(re)));
        return Write(re);
    }

    static GObj DigestRow(string domain, string value)
    {
        var d = new GObj();
        d.Set("algorithm", DigestAlgorithm);
        d.Set("canonicalization", DigestCanonicalization);
        d.Set("digestDomain", domain);
        d.Set("value", value);
        return d;
    }

    // ---- builder ----
    internal static GObj Build(Engine engine, string fixtureDir)
    {
        var st = new State { E = engine, Dir = fixtureDir };
        Index(st);

        var repos = BuildRepos(st);
        var packages = BuildPackages(st); // builds every producer row too — publication[] and unknowns[] read them back
        var dependencies = BuildDependencies(st);
        var membership = BuildMembership(st);
        var publication = BuildPublication(st);
        var units = BuildReleaseUnits(st);
        var unknowns = BuildUnknowns(st);

        var doc = new GObj();
        doc.Set("schemaVersion", SchemaVersion);
        doc.Set("digest", new GObj()); // placeholders — both digests are computed over the finished record
        doc.Set("semanticDigest", new GObj());
        doc.Set("generator", Generator());
        doc.Set("snapshot", Snapshot(st));
        if (engine.ScopeEcho() is { } scope)
        {
            var s = new GObj();
            s.Set("mode", scope.Mode);
            s.Opt("includedCount", scope.IncludedCount);
            s.Opt("outOfScope", scope.OutOfScope is { Count: > 0 } o ? new GArr().Strs(o) : null);
            doc.Set("scope", s);
        }
        doc.Set("repos", repos);
        doc.Set("packages", packages);
        doc.Set("dependencies", dependencies);
        doc.Set("buildMembership", membership);
        doc.Set("publication", publication);
        doc.Set("releaseUnits", units);
        doc.Set("unknowns", unknowns);
        doc[1] = ("digest", DigestRow(DigestDomain, DocumentDigestOf(doc)));
        doc[2] = ("semanticDigest", DigestRow(SemanticDomain, SemanticDigestOf(doc)));
        return doc;
    }

    // the raw identity of the inputs: every PRESENT known input at its raw-byte sha256, and the names
    // of any other top-level file — listed for transparency, never read, outside every guarantee
    static GObj Snapshot(State st)
    {
        var s = new GObj();
        s.Set("repos", new GArr().Strs(st.RepoIds));
        var inputDir = Path.Combine(st.Dir, "input");
        var known = Manifest.KnownInputs.ToHashSet(StringComparer.Ordinal);
        var files = Directory.Exists(inputDir) ? Directory.GetFiles(inputDir) : Array.Empty<string>();
        var hashes = new GObj();
        foreach (var name in files.Select(Path.GetFileName).Where(n => n is not null && known.Contains(n)).OrderBy(n => n, StringComparer.Ordinal))
            hashes.Set(name!, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(inputDir, name!)))).ToLowerInvariant()); // RAW BYTES — encoding/BOM differences stay distinct
        s.Set("inputSha256", hashes);
        var others = files.Select(Path.GetFileName).Where(n => n is not null && !known.Contains(n)).Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList();
        s.Opt("otherInputs", others.Count > 0 ? new GArr().Strs(others) : null);
        return s;
    }

    // ---- identity and indexes ----
    sealed class State
    {
        public Engine E = null!;
        public string Dir = "";
        public SortedSet<string> RepoIds = new(StringComparer.Ordinal); // every repo the engine knows — repos[], buildMembership and snapshot.repos all read this one set
        // spelling sets, registry.v1's ladder: lockfile > deps.json > declared-pin > any-fact > producer > declared-external
        public Dictionary<string, SortedSet<string>> LockSpell = New(), DepsSpell = New(), PinSpell = New(), FactSpell = New(), ProducerSpell = New(), DeclaredSpell = New(), PackSpell = New();
        public Dictionary<string, List<ProducerClaim>> ClaimsBy = new(); // repo + "\0" + folded id -> the scan claims for one producer identity
        public Dictionary<string, List<ProducerEntry>> RowsBy = new();   // repo + "\0" + folded id -> the fused rows for one producer identity
        public List<(string Repo, string Pkg)> Producers = new();        // producer identities, ordinal by (repo, folded id)
        public Dictionary<string, ProducerFact> Facts = new();           // the same key -> what the producer row stated
        public Dictionary<string, string?> ClosureWhy = new();           // repo -> why closure coverage is not complete (null when it is) — set by Coverage, read by BuildUnknowns
        public Dictionary<string, string[]> RepoFrameworks = new(StringComparer.Ordinal); // the repo-frameworks channel: the fallback when the structure channel is absent
        public Dictionary<string, ScanRead> Coverage = new(StringComparer.Ordinal);
        public HashSet<string> Produced = new(StringComparer.OrdinalIgnoreCase), Declared = new(StringComparer.OrdinalIgnoreCase), Consumed = new(StringComparer.OrdinalIgnoreCase), Referenced = new(StringComparer.OrdinalIgnoreCase);
    }

    // what the scan-coverage records of ONE repository identity say, together. Two records may
    // name one repository — the same spelling, a normalized alias, a declared mirror — and they may
    // disagree. The planner keeps the last record it read (its own order-sensitivity, reported for
    // planner review and unchanged here); the graph reads EVERY record: the least favorable status,
    // and every gap any of them named. A repeated gap is one gap; a gap beside a complete record is
    // still a gap.
    sealed class ScanRead
    {
        public string Status = "complete"; // complete only when every record says complete
        public List<string> Gaps = new();
        public int Records;
        public readonly List<string> Statuses = new(); // one per record, in arrival order
        public bool Disagree => Statuses.Distinct(StringComparer.Ordinal).Count() > 1;
    }

    // what a producer row stated — BuildUnknowns reads it back instead of deriving a second time
    sealed class ProducerFact
    {
        public GObj Row = new(); // packages[] reads the very row that was built, never a second build of it
        public string Spelling = "", PublicationStatus = "unknown";
        public List<string> Versions = new(), Statuses = new();
        public bool VersionAmbiguous, StatusAmbiguous;
        public string PackStatus = "unknown";
        public int Unresolved, Omitted;
        public List<string> UnknownProjects = new();
    }

    static Dictionary<string, SortedSet<string>> New() => new(StringComparer.OrdinalIgnoreCase);
    static string Pk(string id) => id.ToLowerInvariant(); // dictionary/tuple key form (house style, SPEC-007)
    static string Pk2(string repo, string id) => repo + "\0" + id.ToLowerInvariant();

    static void Index(State st)
    {
        var e = st.E;
        void Note(Dictionary<string, SortedSet<string>> sets, string? id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (!sets.TryGetValue(id!, out var set)) sets[id!] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add(id!);
        }

        foreach (var (_, rows) in e.LockRowsView)
            foreach (var row in rows) Note(row.Provenance is null ? st.LockSpell : st.DepsSpell, row.PackageId);
        foreach (var (_, facts) in e.FactsView)
            foreach (var f in facts)
            {
                Note(st.FactSpell, f.PackageId);
                if (Apply.IsExactPin(f.DeclaredConstraint ?? "")) Note(st.PinSpell, f.PackageId);
            }
        foreach (var (repo, entry) in e.ProducerRowsView)
        {
            Note(st.ProducerSpell, entry.PackageId);
            st.Produced.Add(entry.PackageId);
            var k = Pk2(repo, entry.PackageId);
            if (!st.RowsBy.ContainsKey(k)) st.Producers.Add((repo, Pk(entry.PackageId)));
            (st.RowsBy.GetValueOrDefault(k) ?? (st.RowsBy[k] = new())).Add(entry);
        }
        st.Producers.Sort((a, b) => Ord(a.Repo, b.Repo) != 0 ? Ord(a.Repo, b.Repo) : Ord(a.Pkg, b.Pkg));
        foreach (var x in e.ExternalView) { Note(st.DeclaredSpell, x.PackageId); st.Declared.Add(x.PackageId ?? ""); }
        foreach (var id in st.LockSpell.Keys.Concat(st.DepsSpell.Keys).Concat(st.PinSpell.Keys).Concat(st.FactSpell.Keys)) st.Consumed.Add(id);

        // claims[] is typed HERE, in its one reader — the registry's precedent for producer-evidence
        // specifics (a bad provenance is refused by `ua registry`, not by every command): the planner
        // never reads a claim, so a broken row must not block a plan, and must never reach the graph
        // as if it were evidence
        foreach (var c in e.ClaimsView)
        {
            if (string.IsNullOrWhiteSpace(c.Repo) || string.IsNullOrWhiteSpace(c.PackageId))
                throw new UaException("malformed input producer-evidence.v0.json: claims[] entry with an empty repo or packageId — a claim names one producer identity");
            if (c.ClaimProvenance is not ("ci-defined" or "project-declared"))
                throw new UaException($"malformed input producer-evidence.v0.json: claims[] entry '{c.Repo}/{c.PackageId}' claimProvenance '{c.ClaimProvenance}' not in ci-defined|project-declared");
            if (new[] { c.PackDependenciesOmittedCount, c.PackDependencyCount, c.PackDependencyUnresolvedCount, c.PackDependencyEvidenceCount, c.PackDependencyEvidenceOmittedCount, c.PackDependencyReferenceOmittedCount }.Any(n => n < 0))
                throw new UaException($"malformed input producer-evidence.v0.json: claims[] entry '{c.Repo}/{c.PackageId}' carries a negative count — a count is never below zero");
            var repo = e.RepoIdentity(c.Repo);
            (st.ClaimsBy.GetValueOrDefault(Pk2(repo, c.PackageId)) ?? (st.ClaimsBy[Pk2(repo, c.PackageId)] = new())).Add(c);
            foreach (var d in c.PackDependencies ?? new List<string>()) Note(st.PackSpell, d.Trim()); // a package only named here is still a node
            foreach (var row in c.PackDependencyEvidence ?? new List<PackDependencyEvidenceRow>()) Note(st.PackSpell, row.PackageId);
        }
        st.Referenced.UnionWith(st.PackSpell.Keys);

        // every record of one repository identity is read: none is dropped for being earlier
        foreach (var c in e.CoverageView)
        {
            var repo = e.RepoIdentity(c.Repo);
            var status = c.Status == "complete" ? "complete" : "gaps"; // a status the planner does not know reads as gaps: conservative
            if (!st.Coverage.TryGetValue(repo, out var read)) st.Coverage[repo] = read = new ScanRead { Gaps = c.Gaps?.ToList() ?? new List<string>() };
            else read.Gaps = read.Gaps.Concat(c.Gaps ?? new List<string>()).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            read.Records++;
            read.Statuses.Add(status);
            read.Status = read.Status == "complete" && status == "complete" ? "complete" : "gaps"; // the least favorable
        }

        // the repo-frameworks channel — the upgrade-plan layer's contract, read here only as the
        // per-repo fallback for repos[] when the structure channel is absent
        var fwPath = Path.Combine(st.Dir, "input", "repo-frameworks.v0.json");
        if (File.Exists(fwPath))
        {
            try
            {
                var fw = JsonSerializer.Deserialize<RepoFrameworksFile>(File.ReadAllText(fwPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (fw is not null)
                    foreach (var r in fw.Repos ?? new List<RepoFrameworksRepo>())
                    {
                        var tfms = (r.Tfms ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.Ordinal).ToList();
                        if (tfms.Count > 0) st.RepoFrameworks[e.RepoIdentity(r.Repo)] = tfms.ToArray();
                    }
            }
            catch (JsonException) { /* an unparseable frameworks channel is no TFM evidence — never guessed (the upgrade-plan layer's own rule) */ }
        }

        foreach (var r in e.AllReposView()) st.RepoIds.Add(r);
        foreach (var r in e.StructureView.Keys) st.RepoIds.Add(r);
        foreach (var r in st.RepoFrameworks.Keys) st.RepoIds.Add(r);
        foreach (var k in st.ClaimsBy.Keys) st.RepoIds.Add(k[..k.IndexOf('\0')]);
    }

    static int Ord(string? a, string? b) => string.CompareOrdinal(a ?? "", b ?? "");

    // registry.v1's spelling ladder, verbatim (ordinal-first within each class), plus ONE lowest
    // rung: a package named only by pack-dependency evidence. One spelling per identity.
    static string SpellingOf(State st, string key) =>
        st.LockSpell.TryGetValue(key, out var ls) && ls.Count > 0 ? ls.Min!
        : st.DepsSpell.TryGetValue(key, out var ds) && ds.Count > 0 ? ds.Min!
        : st.PinSpell.TryGetValue(key, out var ps) && ps.Count > 0 ? ps.Min!
        : st.FactSpell.TryGetValue(key, out var fs) && fs.Count > 0 ? fs.Min!
        : st.ProducerSpell.TryGetValue(key, out var pr) && pr.Count > 0 ? pr.Min!
        : st.DeclaredSpell.TryGetValue(key, out var dx) && dx.Count > 0 ? dx.Min!
        : st.PackSpell.TryGetValue(key, out var pk) && pk.Count > 0 ? pk.Min!
        : key;

    // ---- repos[] ----
    static GArr BuildRepos(State st)
    {
        var rows = new GArr();
        foreach (var repo in st.RepoIds)
        {
            var structure = st.E.StructureView.GetValueOrDefault(repo);
            var projects = structure?.Projects ?? new List<RepoStructureProject>();

            var row = new GObj();
            row.Set("repo", repo);
            row.Set("ownership", st.E.OwnershipOfRepo(repo));
            row.Set("archived", st.E.RepoIsArchived(repo));
            var tfms = projects.SelectMany(p => p.Tfms).Distinct(IgnoreCase).OrderBy(t => t, StringComparer.Ordinal).ToList();
            if (structure is null && st.RepoFrameworks.TryGetValue(repo, out var fw)) tfms = fw.ToList(); // the structure channel is absent: the repo-frameworks channel stands in
            row.Set("tfms", new GArr().Strs(tfms));
            var pj = new GArr();
            foreach (var p in projects)
            {
                var po = new GObj();
                po.Set("path", p.Path);
                po.Set("tfms", new GArr().Strs(p.Tfms));
                pj.Add(po);
            }
            row.Set("projects", pj);
            row.Set("solutions", new GArr().Strs(structure?.Solutions ?? new List<string>()));
            row.Set("coverage", Coverage(st, repo, structure, projects));
            rows.Add(row);
        }
        return rows;
    }

    static readonly Regex LongTfm = new(@"^\.(NETCoreApp|NETStandard|NETFramework),Version=v(\d+(?:\.\d+)*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // a framework to its short form: .NETCoreApp,Version=v10.0 -> net10.0; .NETFramework,Version=v4.8
    // -> net48; .NETStandard,Version=v2.1 -> netstandard2.1. Anything else passes through verbatim.
    internal static string ShortTfm(string tfm)
    {
        var t = tfm.Trim();
        var m = LongTfm.Match(t);
        if (!m.Success) return t;
        var nums = m.Groups[2].Value;
        return m.Groups[1].Value.ToUpperInvariant() switch
        {
            "NETFRAMEWORK" => "net" + nums.Replace(".", ""),
            "NETSTANDARD" => "netstandard" + nums,
            _ => "net" + nums,
        };
    }

    // a repo-relative path as one form: forward slashes, no leading ./
    internal static string NormPath(string p)
    {
        var t = p.Trim().Replace('\\', '/');
        while (t.StartsWith("./", StringComparison.Ordinal)) t = t[2..];
        return t;
    }

    // THE producing projects of one producer identity, as the document lists and counts them
    // everywhere: the distinct project paths its claims name, normalized and compared EXACTLY.
    // One definition, so projectPaths, the pack aggregate, edge attribution, the unknown counts and
    // closure coverage can never disagree about how many projects a producer has.
    static List<string> ProjectsOf(State st, string repo, string packageId) =>
        (st.ClaimsBy.GetValueOrDefault(Pk2(repo, packageId)) ?? new List<ProducerClaim>()).Where(c => !string.IsNullOrWhiteSpace(c.ProjectPath))
        .Select(c => NormPath(c.ProjectPath!)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

    // the directory a repo-relative path sits in ("/"-separated; "" at the repository root)
    static string DirOf(string path)
    {
        var p = NormPath(path);
        var cut = p.LastIndexOf('/');
        return cut < 0 ? "" : p[..cut];
    }

    // the project a closure source is attributed to: THE project evidenced in its directory (for a
    // built deps.json, the directory above /bin/). Zero matches, or two projects in one directory,
    // place nothing — evidence that cannot be placed makes coverage unknown. A project path is
    // compared EXACTLY, like every other path in this document.
    static string? Attribute(string sourcePath, bool built, List<RepoStructureProject> projects)
    {
        var p = NormPath(sourcePath);
        string dir;
        if (built)
        {
            // a built manifest lives under the project's own bin/: the directory above /bin/ IS the
            // project's directory (src/Old/bin/Release/net8.0/Old.deps.json -> src/Old)
            var bin = p.IndexOf("/bin/", StringComparison.Ordinal);
            dir = bin > 0 ? p[..bin] : DirOf(p);
        }
        else dir = DirOf(p); // a lockfile sits beside its project (src/Api/packages.lock.json -> src/Api)
        var hits = projects.Where(x => string.Equals(DirOf(x.Path), dir, StringComparison.Ordinal)).Select(x => x.Path).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    sealed class ClosureSource { public string Kind = "", Path = ""; public bool Provable; public string? Project; public List<string> Frameworks = new(); }

    static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase; // frameworks and repository identities — never a project path

    // A PROJECT PATH IS COMPARED EXACTLY. A path is what the scanner wrote; whether two spellings
    // denote one file is not evidenced and is never assumed, so `src/core/Core.csproj` beside
    // `src/Core/Core.csproj` is a second project everywhere — in the pack aggregate, in closure
    // coverage and in edge attribution. (Package identity alone stays case-insensitive: that is
    // NuGet's rule, not the filesystem's.) The projects closure coverage is stated over are
    // therefore the evidenced inventory PLUS, when an inventory exists, every project a producer
    // claim of this repository names that the inventory does not list: such a project declares no
    // evidenced framework and holds no closure source, so it reads unknown and keeps the
    // repository's coverage from reading complete. With no off-inventory project the list IS the
    // inventory, unchanged.
    static List<RepoStructureProject> CoverageProjects(State st, string repo, RepoStructureRepo? structure, List<RepoStructureProject> inventory, out List<string> offInventory)
    {
        offInventory = new List<string>();
        if (structure is null) return inventory;
        var known = inventory.Select(p => NormPath(p.Path)).ToHashSet(StringComparer.Ordinal);
        offInventory = st.ClaimsBy.Where(kv => kv.Key.StartsWith(repo + "\0", StringComparison.Ordinal)).SelectMany(kv => kv.Value)
            .Where(c => !string.IsNullOrWhiteSpace(c.ProjectPath)).Select(c => NormPath(c.ProjectPath!)).Where(p2 => !known.Contains(p2))
            .Distinct(StringComparer.Ordinal).ToList();
        offInventory.Sort(StringComparer.Ordinal);
        if (offInventory.Count == 0) return inventory;
        var all = new List<RepoStructureProject>(inventory);
        all.AddRange(offInventory.Select(p2 => new RepoStructureProject { Path = p2, Tfms = new List<string>() }));
        all.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path)); // one ordinal order by path, as the inventory alone has
        return all;
    }

    static GObj Coverage(State st, string repo, RepoStructureRepo? structure, List<RepoStructureProject> projects)
    {
        var e = st.E;
        projects = CoverageProjects(st, repo, structure, projects, out var offInventory);
        var scan = st.Coverage.GetValueOrDefault(repo);
        var scanStatus = scan is null ? "none" : scan.Status;
        var c = new GObj();
        c.Set("scan", scanStatus);
        c.Set("scanGaps", scanStatus == "gaps" ? scan!.Gaps.Count : 0);
        c.Set("structure", structure is null ? "absent" : "evidenced");

        // one entry per closure source = one lockfile path / one built manifest path
        var sources = new List<ClosureSource>();
        foreach (var g in (e.LockRowsView.GetValueOrDefault(repo) ?? new List<LockRow>()).GroupBy(r => r.Lockfile ?? ""))
            sources.Add(new ClosureSource
            {
                Kind = g.First().Provenance is null ? "lockfile" : "deps.json",
                Path = g.Key,
                Provable = g.All(r => e.RowIsProvable(repo, r)),
                Frameworks = g.Where(r => !string.IsNullOrWhiteSpace(r.Tfm)).Select(r => ShortTfm(r.Tfm!)).Distinct(IgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList(),
            });
        sources.ForEach(s => s.Project = structure is null ? null : Attribute(s.Path, s.Kind == "deps.json", projects));
        var kinds = new List<string>();
        if (sources.Any(s => s.Kind == "lockfile")) kinds.Add("lockfile");
        if (sources.Any(s => s.Kind == "deps.json")) kinds.Add("deps.json");
        c.Set("closureKinds", new GArr().Strs(kinds));
        var closure = new GArr();
        foreach (var s in sources.OrderBy(s => s.Path, StringComparer.Ordinal))
        {
            var so = new GObj();
            so.Set("kind", s.Kind);
            so.Set("path", s.Path);
            so.Set("provable", s.Provable);
            so.Opt("projectPath", s.Project);
            so.Set("frameworks", new GArr().Strs(s.Frameworks));
            closure.Add(so);
        }
        c.Set("closure", closure);
        c.Opt("buildFreshness", e.BuildFreshnessOf(repo));

        // per project: which of its DECLARED frameworks a provable source attributed to it has rows for
        var perProject = new GArr();
        var unknownProjects = new List<string>();
        foreach (var p in projects)
        {
            var declared = p.Tfms.Select(ShortTfm).Distinct(IgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList();
            var own = sources.Where(s => s.Provable && s.Project is not null && string.Equals(s.Project, p.Path, StringComparison.Ordinal)).ToList();
            var covered = declared.Where(f => own.Any(s => s.Frameworks.Any(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase)))).ToList();
            var complete = declared.Count > 0 && own.All(s => s.Frameworks.Count > 0) && covered.Count == declared.Count;
            var unknown = declared.Count == 0 || own.Any(s => s.Frameworks.Count == 0);
            if (unknown) unknownProjects.Add(p.Path);
            var po = new GObj();
            po.Set("path", p.Path);
            po.Set("frameworks", new GArr().Strs(declared));
            po.Set("covered", new GArr().Strs(covered));
            po.Set("status", unknown ? "unknown" : complete ? "complete" : "partial");
            perProject.Add(po);
        }
        var unattributable = sources.Where(s => structure is not null && s.Project is null).Select(s => s.Path).OrderBy(x => x, StringComparer.Ordinal).ToList();
        const string Tail = " - no negative conclusion may be drawn for this repo";
        string status; // complete: the ONLY state in which a negative conclusion may be drawn
        string? why;
        if (structure is null) { status = "unknown"; why = "closure coverage is unknown: the project inventory is not evidenced, so no closure source can be placed" + Tail; }
        else if (projects.Count == 0) { status = "unknown"; why = "closure coverage is unknown: no project is evidenced for this repo" + Tail; }
        else if (unattributable.Count > 0) { status = "unknown"; why = $"closure coverage is unknown: {unattributable.Count} closure source(s) match no single evidenced project ({string.Join(", ", unattributable)})" + Tail; }
        else if (offInventory.Count > 0)
        {
            // said for a human reader, never relied on: a spelling that differs from an inventoried
            // project only in case most likely denotes the same file on a case-insensitive checkout —
            // which is not evidenced, so it stays a second project and the coverage stays unknown
            var inventoryPaths = structure!.Projects.Select(p2 => NormPath(p2.Path)).ToList();
            var described = offInventory.Select(p2 => inventoryPaths.FirstOrDefault(x => string.Equals(x, p2, StringComparison.OrdinalIgnoreCase)) is { } near && near != p2 ? $"{p2} (differs only in case from {near})" : p2).ToList();
            status = "unknown"; why = $"closure coverage is unknown: {offInventory.Count} producing project(s) named by claims match no evidenced inventory entry ({string.Join(", ", described)}) - a project path is compared exactly; whether both exist is not evidenced" + Tail;
        }
        else if (unknownProjects.Count > 0) { status = "unknown"; why = $"closure coverage is unknown: {unknownProjects.Count} of {projects.Count} evidenced project(s) declare no framework, or hold a provable source that names none ({string.Join(", ", unknownProjects)})" + Tail; }
        else
        {
            var nComplete = perProject.Count(o => o is GObj po && po.Any(kv => kv.Key == "status" && (string)kv.Value == "complete"));
            status = nComplete == projects.Count ? "complete" : "partial";
            why = nComplete == projects.Count ? null : $"closure coverage is partial: {nComplete} of {projects.Count} evidenced project(s) have provable closure evidence for every framework they declare" + Tail;
        }
        st.ClosureWhy[repo] = why;
        var cc = new GObj();
        cc.Set("status", status);
        cc.Set("projects", perProject);
        c.Set("closureCoverage", cc);
        return c;
    }

    // ---- packages[] and producers[] ----
    static readonly string[] ProvenanceOrder = { "operator-declared", "ci-defined", "project-declared" };
    static readonly string[] ClaimSourceOrder = { "build-file", "ci-pack-step", "ci-hint-workflow" };
    static int ProvRank(string? p) => p switch { "operator-declared" => 0, "ci-defined" => 1, _ => 2 }; // fusion's class precedence: operator > ci > project
    static int ClaimRank(ProducerClaim c) => c.ClaimProvenance == "ci-defined" ? 0 : 1;

    // the project-file release that emits the pack-dependency family and completed it. A claim from
    // it, or from any later release, that carries none of the family read the project and found no
    // reference to another produced package — evidenced-EMPTY. An older extractor, or the CI lane,
    // carries none because it emits none: unknown, never empty.
    static readonly Regex ExtractorVersionRx = new(@"^project-file/(\d+)\.(\d+)\.(\d+)(?:[-+][0-9A-Za-z.\-+]*)?$", RegexOptions.Compiled);
    static bool EmitsPackEvidence(ProducerClaim c)
    {
        if (c.ClaimProvenance != "project-declared") return false;
        var m = ExtractorVersionRx.Match(c.ExtractorVersion ?? "");
        return m.Success && new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)) >= new Version(0, 4, 2);
    }

    // one claim's own evidence status, from the scanner's own properties
    static (string Status, int Unresolved, int Omitted) PackStatus(ProducerClaim c)
    {
        int unresolved = c.PackDependencyUnresolvedCount ?? 0;
        int omitted = (c.PackDependenciesTruncated == true ? c.PackDependenciesOmittedCount ?? 0 : 0)
                    + (c.PackDependencyEvidenceOmittedCount ?? 0) + (c.PackDependencyReferenceOmittedCount ?? 0);
        bool family = c.PackDependencyCount is not null || (c.PackDependencies is { Count: > 0 }) || c.PackDependenciesTruncated == true
            || c.PackDependenciesOmittedCount is not null || c.PackDependencyUnresolvedCount is not null
            || (c.PackDependencyEvidence is { Count: > 0 }) || c.PackDependencyEvidenceCount is not null
            || c.PackDependencyEvidenceOmittedCount is not null || c.PackDependencyReferenceOmittedCount is not null
            || c.PackDependencyCoverage is not null;
        if (!family) return EmitsPackEvidence(c) ? ("evidenced-empty", 0, 0) : ("unknown", 0, 0);
        if (unresolved > 0 || omitted > 0 || c.PackDependencyCoverage == "partial") return ("partial", unresolved, omitted);
        return (c.PackDependencies is { Count: > 0 }) || (c.PackDependencyCount ?? 0) > 0 ? ("evidenced", 0, 0) : ("evidenced-empty", 0, 0);
    }

    // completeness of ONE observation: a complete read (0) beats partial (1) beats unknown (2)
    static int StatusRank(string s) => s switch { "evidenced" or "evidenced-empty" => 0, "partial" => 1, _ => 2 };

    // The producer row's aggregate, over producing PROJECTS. The evidence describes one project's
    // reference list, so the claims naming one project path are that project's observation:
    //  - within one project, the observation is the WORST of the claims that carry a READ of its
    //    references — a partial read beside a complete one leaves the project partial, with its
    //    counts. Contradictory evidence is never discarded.
    //  - a claim that carries no read is SILENT, not evidence: the CI lane never emits the family and
    //    an older extractor did not. A silent observation adds no status and no count, so it can
    //    never degrade a read; a project nobody has read is unknown.
    // ACROSS projects the aggregate is the worst. A claim naming no project adds neither a project
    // nor evidence; a producer with no attributed project is unknown. Every claim keeps its own
    // status in claims[], so a reader that wants the strictest reading — any unknown claim — can
    // compute it, and tells a silent CI observation by claimProvenance beside status unknown.
    static (string Status, int Unresolved, int Omitted, List<string> UnknownProjects) AggregatePack(List<ProducerClaim> claims)
    {
        var unknownProjects = new List<string>();
        int unresolved = 0, omitted = 0, worst = 0; // 0 complete, 1 partial, 2 unknown — over projects
        bool anyProject = false, anyEvidenced = false;
        foreach (var g in claims.Where(c => !string.IsNullOrWhiteSpace(c.ProjectPath)).GroupBy(c => NormPath(c.ProjectPath!), StringComparer.Ordinal)) // one group = one project PATH, exactly compared
        {
            anyProject = true;
            var reads = g.Select(PackStatus).ToList();
            var speaking = reads.Where(s => s.Status != "unknown").ToList();
            var observation = speaking.Count > 0 ? speaking : reads; // the reads when there are any; otherwise every claim is silent and the project is unknown
            unresolved += observation.Sum(s => s.Unresolved);
            omitted += observation.Sum(s => s.Omitted);
            var rank = observation.Select(s2 => StatusRank(s2.Status)).Max(); // the WORST over what the project's claims read (lower is more complete); with only silent claims left it is unknown
            if (rank == 2) unknownProjects.Add(g.Key);
            else if (rank == 0 && observation.Any(s => s.Status == "evidenced")) anyEvidenced = true;
            worst = Math.Max(worst, rank);
        }
        var status = !anyProject || worst == 2 ? "unknown" : worst == 1 ? "partial" : anyEvidenced ? "evidenced" : "evidenced-empty";
        return (status, unresolved, omitted, unknownProjects);
    }

    static GObj PackRow(string status, int unresolved, int omitted)
    {
        var p = new GObj();
        p.Set("status", status);
        p.Set("unresolvedCount", unresolved);
        p.Set("omittedCount", omitted);
        return p;
    }

    static GArr BuildPackages(State st)
    {
        var ids = new SortedSet<string>(IgnoreCase);
        ids.UnionWith(st.Produced); ids.UnionWith(st.Consumed); ids.UnionWith(st.Declared); ids.UnionWith(st.Referenced);
        foreach (var (repo, pkg) in st.Producers) ProducerRow(st, repo, pkg); // every producer row is built exactly once; packages[] reads the same rows back
        var nodes = ids.Select(id => (Spelling: SpellingOf(st, id), Id: id)).GroupBy(x => x.Spelling, StringComparer.Ordinal).Select(g => g.First()).OrderBy(x => x.Spelling, StringComparer.Ordinal);
        var rows = new GArr();
        foreach (var n in nodes)
        {
            var p = new GObj();
            p.Set("packageId", n.Spelling);
            p.Set("boundary", st.Produced.Contains(n.Id) ? "internal" : st.Declared.Contains(n.Id) ? "external" : "unknown"); // registry.v1's boundary: produced / declared external and not produced / neither
            var producers = new GArr();
            foreach (var (repo, pkg) in st.Producers.Where(k => string.Equals(k.Pkg, n.Id, StringComparison.OrdinalIgnoreCase))) producers.Add(st.Facts[Pk2(repo, pkg)].Row);
            p.Set("producers", producers);
            rows.Add(p);
        }
        return rows;
    }

    static GObj ProducerRow(State st, string repo, string id)
    {
        var rows = st.RowsBy[Pk2(repo, id)];
        var claims = st.ClaimsBy.GetValueOrDefault(Pk2(repo, id)) ?? new List<ProducerClaim>();

        // the winning row as fusion recorded it: evidence outranks class, class breaks ties (ingest's own order)
        var ordered = rows.Select((r, i) => (r, i)).OrderBy(x => string.IsNullOrEmpty(x.r.ProducedVersion) ? 1 : 0).ThenBy(x => ProvRank(x.r.Provenance)).ThenBy(x => x.r.ProducedVersion ?? "", StringComparer.Ordinal).ThenBy(x => x.i).ToList();
        var winnerProv = ordered[0].r.Provenance ?? Ingest.MarkerProvenance(ordered[0].r); // pre-spec entries: the in-band marker classifies
        if (winnerProv is not ("operator-declared" or "ci-defined" or "project-declared"))
            throw new UaException($"malformed input producer-evidence.v0.json: producer '{ordered[0].r.Repo}/{ordered[0].r.PackageId}' provenance '{winnerProv}' not in project-declared|operator-declared|ci-defined");

        // the fused rows AND the pre-fusion claims: a scan contradicting itself is not resolved by
        // fusion picking a winner — the disagreement stays visible and the version is never guessed
        var versions = rows.Where(r => !string.IsNullOrEmpty(r.ProducedVersion)).Select(r => r.ProducedVersion!)
            .Concat(claims.Where(c => !string.IsNullOrEmpty(c.Version)).Select(c => c.Version!))
            .Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
        var statuses = rows.Where(r => !string.IsNullOrEmpty(r.PublicationStatus)).Select(r => r.PublicationStatus!).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var fact = new ProducerFact { Spelling = SpellingOf(st, id), Versions = versions, Statuses = statuses, VersionAmbiguous = versions.Count >= 2, StatusAmbiguous = statuses.Count >= 2 };

        var p = new GObj();
        p.Set("repo", repo);
        p.Set("provenance", winnerProv);
        // every class that claimed this identity, in the fused rows OR only in a claim — a collapsed
        // producer entry is lossy, and a row whose projectPaths come from a project-declared claim
        // must not read as CI-only
        p.Set("provenances", new GArr().Strs(ProvenanceOrder.Where(c => rows.Any(r => (r.Provenance ?? Ingest.MarkerProvenance(r)) == c) || claims.Any(cl => cl.ClaimProvenance == c))));
        p.Opt("producedVersion", versions.Count == 1 ? versions[0] : null); // omitted when unevidenced AND when the rows disagree
        fact.PublicationStatus = fact.StatusAmbiguous ? "unknown" : statuses.Count == 1 && statuses[0] is "published" or "unpublished" ? statuses[0] : "unknown";
        p.Set("publicationStatus", fact.PublicationStatus); // operator-declared only; anything not stated reads unknown, never assumed published
        p.Set("projectPaths", new GArr().Strs(ProjectsOf(st, repo, id)));
        p.Set("workflowPaths", new GArr().Strs(claims.Where(c => !string.IsNullOrWhiteSpace(c.WorkflowPath)).Select(c => c.WorkflowPath!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)));
        p.Set("identityProvenance", new GArr().Strs(claims.Where(c => !string.IsNullOrWhiteSpace(c.PackageIdProvenance)).Select(c => c.PackageIdProvenance!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)));
        p.Set("claimSources", new GArr().Strs(ClaimSourceOrder.Where(s => s == "build-file" ? claims.Any(c => c.ClaimProvenance == "project-declared") : claims.Any(c => c.PackSignals == s))));
        // §12 order (provenance rank, project, workflow, extractor, version), and TOTAL: the row's own
        // canonical text breaks the last tie, so the order is never a function of input order
        var claimRows = new GArr();
        var claimItems = new List<(GObj Row, object[] Order)>();
        foreach (var c in claims)
        {
            var co = new GObj();
            co.Set("claimProvenance", c.ClaimProvenance);
            co.Opt("version", string.IsNullOrEmpty(c.Version) ? null : c.Version);
            co.Opt("extractorVersion", string.IsNullOrEmpty(c.ExtractorVersion) ? null : c.ExtractorVersion);
            co.Opt("projectPath", string.IsNullOrWhiteSpace(c.ProjectPath) ? null : NormPath(c.ProjectPath!));
            co.Opt("workflowPath", string.IsNullOrWhiteSpace(c.WorkflowPath) ? null : c.WorkflowPath);
            co.Opt("packageIdProvenance", c.PackageIdProvenance);
            co.Opt("packageIdSource", c.PackageIdSource);
            co.Opt("packSignals", c.PackSignals);
            var ps = PackStatus(c);
            co.Set("packDependencyEvidence", PackRow(ps.Status, ps.Unresolved, ps.Omitted));
            claimItems.Add((co, new object[] { ClaimRank(c), c.ProjectPath ?? "", c.WorkflowPath ?? "", c.ExtractorVersion ?? "", c.Version ?? "" }));
        }
        foreach (var item in claimItems.OrderBy(i => (int)i.Order[0]).ThenBy(i => (string)i.Order[1], StringComparer.Ordinal).ThenBy(i => (string)i.Order[2], StringComparer.Ordinal).ThenBy(i => (string)i.Order[3], StringComparer.Ordinal).ThenBy(i => (string)i.Order[4], StringComparer.Ordinal).ThenBy(i => Write(i.Row), StringComparer.Ordinal))
            claimRows.Add(item.Row);
        p.Set("claims", claimRows);
        var agg = AggregatePack(claims);
        p.Set("packDependencyEvidence", PackRow(agg.Status, agg.Unresolved, agg.Omitted));
        fact.PackStatus = agg.Status; fact.Unresolved = agg.Unresolved; fact.Omitted = agg.Omitted; fact.UnknownProjects = agg.UnknownProjects;
        fact.Row = p;
        st.Facts[Pk2(repo, id)] = fact;
        return p;
    }

    // ---- dependencies[] ----
    static readonly string[] RelationOrder = { "declared", "proven-direct", "proven-transitive", "proven-unclassified", "unproven", "pack-dependency" };
    static readonly string[] KindOrder = { "package-reference", "central-pin", "version-override", "packages.config", "lockfile", "deps.json", "project-reference" };
    static readonly string[] FreshnessValues = { "fresh", "stale", "none", "fresh-by-build", "unknown" };
    static readonly string[] ConstraintSources = { "Project", "Directory.Packages.props", "VersionOverride", "packages.config" };

    // §12: (from repo, from package id, from project path, to package id, relation, evidence kind,
    // evidence path, lockfile, framework, line, via, version) — one ordinal key, never input order
    static string EdgeKey(string fromRepo, string fromPkg, string fromProject, string toPkg, string relation, string kind, string path, string lockfile, string tfm, int? line, string via, string version) =>
        fromRepo + "\0" + fromPkg + "\0" + fromProject + "\0" + toPkg + "\0" + Array.IndexOf(RelationOrder, relation).ToString(CultureInfo.InvariantCulture) + "\0"
        + Array.IndexOf(KindOrder, kind).ToString(CultureInfo.InvariantCulture) + "\0" + path + "\0" + lockfile + "\0" + tfm + "\0" + (line is { } l ? l : 0).ToString("D8", CultureInfo.InvariantCulture) + "\0" + via + "\0" + version;

    static GArr BuildDependencies(State st)
    {
        var e = st.E;
        var edges = new List<(string Key, GObj Row)>();

        // declared — one edge per reference site: what the source says, no resolution
        foreach (var (repo, facts) in e.FactsView)
            foreach (var f in facts)
            {
                var kind = f.Format == "cpm" ? "central-pin" : f.Format == "packages.config" ? "packages.config" : f.ConstraintSource == "VersionOverride" ? "version-override" : "package-reference";
                var spelling = SpellingOf(st, Pk(f.PackageId));
                var from = new GObj();
                from.Set("repo", repo);
                if (kind == "central-pin") from.Opt("projects", f.Projects is { Count: > 0 } pr ? new GArr().Strs(pr) : null); // the projects whose references this one pin feeds
                else from.Opt("projectPath", string.IsNullOrEmpty(f.Path) ? null : f.Path);
                var to = new GObj();
                to.Set("packageId", spelling);
                var ev = new GObj();
                ev.Set("kind", kind);
                ev.Opt("path", string.IsNullOrEmpty(f.Path) ? null : f.Path);
                ev.Opt("line", f.Line is { } l && l >= 1 ? l : null);
                ev.Opt("endLine", f.EndLine is { } el && el >= 1 ? el : null);
                ev.Opt("commitSha", string.IsNullOrEmpty(f.CommitSha) ? null : f.CommitSha);
                var row = new GObj();
                row.Set("from", from);
                row.Set("to", to);
                row.Set("relation", "declared");
                row.Set("evidence", ev);
                row.Set("declaredConstraint", f.DeclaredConstraint ?? ""); // "" = the reference is evidenced, its version is not — never guessed
                row.Set("constraintSource", ConstraintSources.Contains(f.ConstraintSource ?? "") ? f.ConstraintSource! : kind switch { "central-pin" => "Directory.Packages.props", "version-override" => "VersionOverride", "packages.config" => "packages.config", _ => "Project" });
                row.Opt("tfm", string.IsNullOrEmpty(f.Tfm) ? null : f.Tfm);
                row.Opt("siteSpelling", string.Equals(f.PackageId, spelling, StringComparison.Ordinal) ? null : f.PackageId); // identity is case-insensitive; the site's own spelling is what an edit must match
                edges.Add((EdgeKey(repo, "", kind == "central-pin" ? "" : f.Path, spelling, "declared", kind, f.Path, "", f.Tfm ?? "", f.Line, "", ""), row));
            }

        // closure — one edge per (lockfile, framework, package) row. The relation carries the proof:
        // a provable row is proven-*, an unprovable one is `unproven` whatever relation it states.
        foreach (var (repo, rows) in e.LockRowsView)
            foreach (var r in rows)
            {
                var built = r.Provenance is not null;
                var kind = built ? "deps.json" : "lockfile";
                var relation = !e.RowIsProvable(repo, r) ? "unproven" : r.Type == "direct" ? "proven-direct" : r.Type == "transitive" ? "proven-transitive" : "proven-unclassified"; // unknown directness is NOT direct
                var spelling = SpellingOf(st, Pk(r.PackageId));
                var from = new GObj();
                from.Set("repo", repo);
                var to = new GObj();
                to.Set("packageId", spelling);
                var ev = new GObj();
                ev.Set("kind", kind);
                ev.Opt("lockfile", string.IsNullOrEmpty(r.Lockfile) ? null : r.Lockfile);
                if (r.Provenance is { } prov)
                {
                    // the upstream placeholders ride verbatim; only values inside the contract's
                    // vocabulary are emitted — a value outside it is not proof of anything either way
                    if (Sha256Rx.IsMatch(prov.ManifestSha256 ?? "")) ev.Set("manifestSha256", prov.ManifestSha256!);
                    ev.Opt("buildCommitSha", string.IsNullOrEmpty(prov.BuildCommitSha) ? null : prov.BuildCommitSha);
                    ev.Opt("freshness", FreshnessValues.Contains(prov.Freshness) ? prov.Freshness : null);
                }
                var namesText = Ingest.NamesText(r.Names); // null and "" are DIFFERENT statements: "" says the source listed none; null says it listed nothing at all
                var names = (namesText ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
                var row = new GObj();
                row.Set("from", from);
                row.Set("to", to);
                row.Set("relation", relation);
                row.Set("evidence", ev);
                row.Opt("version", string.IsNullOrEmpty(r.Version) ? null : r.Version);
                row.Set("dependencyRelation", r.Type is "direct" or "transitive" ? r.Type : "unknown"); // the closure's own relation, verbatim; on an unproven row an observation, not a claim
                row.Opt("via", string.IsNullOrEmpty(r.Via) ? null : r.Via);
                row.Opt("dependencyNames", names.Count > 0 ? new GArr().Strs(names) : null);
                // no child list AND the absence does not state "none": a built manifest carries no child
                // detail at all; a lockfile row whose entry has children names none because the scanner
                // bounded the list out of the fact; a row that carries neither a list nor a count (an
                // older ingest, a hand-written row) cannot tell. Only a lockfile row with a stated count
                // of zero — or an explicitly empty list — says the source listed none. Unknown ≠ empty.
                if (namesText is null && (built || r.DependencyCount is null || r.DependencyCount > 0)) row.Set("dependencyNamesOmitted", true);
                row.Opt("tfm", string.IsNullOrEmpty(r.Tfm) ? null : r.Tfm);
                edges.Add((EdgeKey(repo, "", "", spelling, relation, kind, "", r.Lockfile ?? "", r.Tfm ?? "", null, r.Via ?? "", r.Version ?? ""), row));
            }

        // pack-dependency — a produced package's static dependency, read from a project reference
        // between the two producing projects. Directional and unversioned: it establishes no
        // mandatory upgrade and no co-deferral in either direction (§4, §11 rule 5).
        foreach (var (key, claims) in st.ClaimsBy)
        {
            var cut = key.IndexOf('\0');
            var repo = key[..cut];
            var id = key[(cut + 1)..];
            var fromSpelling = SpellingOf(st, id);
            string? SingleProjectOf(string packageId)
            {
                var paths = ProjectsOf(st, repo, packageId);
                return paths.Count == 1 ? paths[0] : null; // several producing projects, or none: the target project is not stated
            }
            GObj From(string project)
            {
                var f = new GObj();
                f.Set("repo", repo);
                f.Set("packageId", fromSpelling);
                f.Set("projectPath", project);
                return f;
            }
            GObj To(string packageId, string? targetProject)
            {
                var t = new GObj();
                t.Set("packageId", SpellingOf(st, Pk(packageId)));
                t.Set("repo", repo);
                t.Opt("projectPath", targetProject);
                return t;
            }
            GObj Edge(GObj from, GObj to, GObj ev, string provenance)
            {
                var row = new GObj();
                row.Set("from", from);
                row.Set("to", to);
                row.Set("relation", "pack-dependency");
                row.Set("evidence", ev);
                row.Opt("targetPackageIdProvenance", string.IsNullOrEmpty(provenance) ? null : provenance);
                return row;
            }
            foreach (var c in claims)
            {
                if (string.IsNullOrWhiteSpace(c.ProjectPath)) continue; // a claim that names no project places no edge
                var project = NormPath(c.ProjectPath);
                var evidenceRows = (c.PackDependencyEvidence ?? new List<PackDependencyEvidenceRow>()).Where(r => !string.IsNullOrWhiteSpace(r.PackageId)).ToList();
                foreach (var er in evidenceRows)
                {
                    var ev = new GObj();
                    ev.Set("kind", "project-reference");
                    ev.Set("path", project);
                    ev.Opt("line", er.Line is { } l && l >= 1 ? l : null);
                    ev.Opt("extractorVersion", string.IsNullOrEmpty(c.ExtractorVersion) ? null : c.ExtractorVersion);
                    ev.Opt("includeHash", Sha256Rx.IsMatch(er.IncludeHash ?? "") ? er.IncludeHash : null); // the reference's hash — the path itself never enters evidence
                    ev.Opt("targetProjectPath", string.IsNullOrWhiteSpace(er.TargetProjectPath) ? null : NormPath(er.TargetProjectPath!));
                    ev.Opt("targetStartLine", er.TargetStartLine is { } s && s >= 1 ? s : null);
                    ev.Opt("targetEndLine", er.TargetEndLine is { } x && x >= 1 ? x : null);
                    var toSpelling = SpellingOf(st, Pk(er.PackageId!));
                    edges.Add((EdgeKey(repo, fromSpelling, project, toSpelling, "pack-dependency", "project-reference", project, "", "", er.Line, "", ""), Edge(From(project), To(er.PackageId!, string.IsNullOrWhiteSpace(er.TargetProjectPath) ? SingleProjectOf(er.PackageId!) : NormPath(er.TargetProjectPath!)), ev, er.PackageIdProvenance ?? "")));
                }
                // a listed dependency with no evidence row of its own (rows beyond the scanner's
                // bound): still a stated dependency, with no line to cite
                var covered = new HashSet<string>(evidenceRows.Select(r => r.PackageId!), IgnoreCase);
                foreach (var d in (c.PackDependencies ?? new List<string>()).Select(x => x.Trim()).Where(x => x.Length > 0 && !covered.Contains(x)).Distinct(IgnoreCase).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var ev = new GObj();
                    ev.Set("kind", "project-reference");
                    ev.Set("path", project);
                    ev.Opt("extractorVersion", string.IsNullOrEmpty(c.ExtractorVersion) ? null : c.ExtractorVersion);
                    var toSpelling = SpellingOf(st, Pk(d));
                    edges.Add((EdgeKey(repo, fromSpelling, project, toSpelling, "pack-dependency", "project-reference", project, "", "", null, "", ""), Edge(From(project), To(d, SingleProjectOf(d)), ev, "")));
                }
            }
        }

        var arr = new GArr();
        // the row's own canonical text breaks the last tie: the order is TOTAL, never a function of input order
        foreach (var (_, row) in edges.OrderBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => Write(x.Row), StringComparer.Ordinal)) arr.Add(row);
        return arr;
    }

    // ---- buildMembership[] — what builds together; never a dependency, never a publication obligation ----
    static GArr BuildMembership(State st)
    {
        var e = st.E;
        var rows = new List<(int Basis, string Key, GObj Row)>();

        foreach (var repo in st.RepoIds)
        {
            var structure = e.StructureView.GetValueOrDefault(repo);
            var projects = structure?.Projects.Select(p => p.Path).ToList() ?? new List<string>();
            var r = new GObj();
            r.Set("basis", "repository");
            r.Set("repo", repo);
            r.Set("projects", new GArr().Strs(projects));
            r.Set("membership", projects.Count > 0 ? "evidenced" : "unknown"); // unknown: no membership was evidenced — not "there is none"
            rows.Add((0, repo + "\0", r));
            // a solution file is an inventory fact: WHICH projects it holds is not evidenced upstream
            foreach (var sln in structure?.Solutions ?? new List<string>())
            {
                var s = new GObj();
                s.Set("basis", "solution");
                s.Set("repo", repo);
                s.Set("projects", new GArr());
                s.Set("path", sln);
                s.Set("membership", "unknown");
                rows.Add((3, repo + "\0" + sln, s));
            }
        }

        // one central pin file feeds every project evidenced to consume a pin from it
        foreach (var group in e.FactsView.SelectMany(kv => kv.Value.Where(f => f.Format == "cpm").Select(f => (kv.Key, f))).GroupBy(x => (x.Key, x.f.Path)))
        {
            var fed = group.SelectMany(x => x.f.Projects ?? new List<string>()).Where(p2 => !string.IsNullOrEmpty(p2)).Distinct(StringComparer.Ordinal).OrderBy(p2 => p2, StringComparer.Ordinal).ToList();
            var shas = group.Select(x => x.f.CommitSha ?? "").Where(s2 => s2.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var ev = new GObj();
            ev.Set("kind", "central-pin");
            ev.Set("path", group.Key.Path);
            ev.Opt("line", group.Count() == 1 && group.First().f.Line is { } l && l >= 1 ? l : null);
            ev.Opt("commitSha", shas.Count == 1 ? shas[0] : null);
            var r = new GObj();
            r.Set("basis", "central-package-management");
            r.Set("repo", group.Key.Key);
            r.Set("projects", new GArr().Strs(fed));
            r.Set("path", group.Key.Path);
            r.Set("membership", "evidenced");
            r.Set("evidence", ev);
            rows.Add((2, group.Key.Key + "\0" + group.Key.Path, r));
        }

        // one project references another: compile-time coupling, from → to, cited at both ends.
        // Every distinct reference line is its own row — evidence is never merged.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, claims) in st.ClaimsBy)
        {
            var cut = key.IndexOf('\0');
            var repo = key[..cut];
            foreach (var c in claims)
            {
                if (string.IsNullOrWhiteSpace(c.ProjectPath)) continue;
                var from = NormPath(c.ProjectPath);
                foreach (var er in (c.PackDependencyEvidence ?? new List<PackDependencyEvidenceRow>()).Where(r2 => !string.IsNullOrWhiteSpace(r2.TargetProjectPath)))
                {
                    var to = NormPath(er.TargetProjectPath!);
                    if (!seen.Add(repo + "\0" + from + "\0" + to + "\0" + er.Line + "\0" + er.IncludeHash)) continue;
                    var ev = new GObj();
                    ev.Set("kind", "project-reference");
                    ev.Set("path", from);
                    ev.Opt("line", er.Line is { } l && l >= 1 ? l : null);
                    ev.Opt("extractorVersion", string.IsNullOrEmpty(c.ExtractorVersion) ? null : c.ExtractorVersion);
                    ev.Opt("includeHash", Sha256Rx.IsMatch(er.IncludeHash ?? "") ? er.IncludeHash : null);
                    ev.Opt("targetProjectPath", to);
                    ev.Opt("targetStartLine", er.TargetStartLine is { } s && s >= 1 ? s : null);
                    ev.Opt("targetEndLine", er.TargetEndLine is { } x && x >= 1 ? x : null);
                    var r = new GObj();
                    r.Set("basis", "project-reference");
                    r.Set("repo", repo);
                    r.Set("projects", new GArr().Strs(new[] { from, to })); // [from, to] by contract — direction, not ordinal
                    r.Set("from", from);
                    r.Set("to", to);
                    r.Set("membership", "evidenced");
                    r.Set("evidence", ev);
                    rows.Add((1, repo + "\0" + from + "\0" + to + "\0" + (er.Line is { } ln ? ln : 0).ToString("D8", CultureInfo.InvariantCulture) + "\0" + er.IncludeHash, r));
                }
            }
        }

        var arr = new GArr();
        foreach (var x in rows.OrderBy(x => x.Basis).ThenBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => Write(x.Row), StringComparer.Ordinal)) arr.Add(x.Row);
        return arr;
    }

    // ---- publication[] — what publishes together, and is it published. No value means independent
    // and no value means mandatory: a shared workflow definition is scope evidence, not an obligation. ----
    static GArr BuildPublication(State st)
    {
        var arr = new GArr();
        foreach (var (repo, pkg) in st.Producers)
        {
            var fact = st.Facts[Pk2(repo, pkg)];
            var r = new GObj();
            r.Set("repo", repo);
            r.Set("packageId", fact.Spelling);
            r.Set("status", fact.PublicationStatus); // operator-declared only: ua holds no publish-receipt evidence
            var coordination = new GArr();
            foreach (var g in (st.ClaimsBy.GetValueOrDefault(Pk2(repo, pkg)) ?? new List<ProducerClaim>())
                .Where(c => c.ClaimProvenance == "ci-defined" && !string.IsNullOrWhiteSpace(c.WorkflowPath))
                .GroupBy(c => c.WorkflowPath!, StringComparer.Ordinal).OrderBy(g2 => repo + "#workflow:" + g2.Key, StringComparer.Ordinal))
            {
                var co = new GObj();
                co.Set("basis", "shared-workflow-definition");
                co.Set("workflowPath", g.Key);
                co.Set("group", repo + "#workflow:" + g.Key);
                co.Set("claimSources", new GArr().Strs(ClaimSourceOrder.Where(s => s != "build-file" && g.Any(c => c.PackSignals == s))));
                coordination.Add(co);
            }
            r.Set("coordination", coordination);
            arr.Add(r);
        }
        return arr;
    }

    // ---- releaseUnits[] — the planner's scheduling model, reported so its assumption is visible ----
    static GArr BuildReleaseUnits(State st)
    {
        var e = st.E;
        var arr = new GArr();
        foreach (var repo in st.RepoIds)
        {
            var pkgs = e.ProducedPkgsOf(repo);
            if (pkgs.Count == 0) continue; // a repo that produces nothing has no unit
            var groups = e.VersionGroupsOf(repo); // the planner's own evidence, dominant group first
            var declared = groups.SelectMany(g => g.Pkgs).Distinct(IgnoreCase).Count();
            var u = new GObj();
            u.Set("repo", repo);
            u.Set("packages", new GArr().Strs(pkgs)); // the planner's natural sort
            u.Set("basis", "assumed-same-repo");
            var v = new GObj();
            v.Set("status", declared < 2 ? "unevidenced" : groups.Count > 1 ? "differs" : "uniform"); // version NUMBERS only — it says nothing about how packages publish
            var ga = new GArr();
            foreach (var g in groups)
            {
                var go = new GObj();
                go.Set("major", g.Major);
                go.Set("version", g.Version);
                go.Set("packages", new GArr().Strs(g.Pkgs));
                ga.Add(go);
            }
            v.Set("groups", ga);
            u.Set("versioning", v);
            arr.Add(u);
        }
        return arr;
    }

    // ---- unknowns[] — every place the document declines to conclude. kind + subject are what a
    // consumer reads; detail is prose for a human. producer-ambiguous carries one more member,
    // dimension, because the two things that can disagree call for different holds and a consumer
    // must not have to parse prose to tell them apart. ----
    static readonly string[] UnknownKinds = { "structure-absent", "solution-membership", "closure-coverage", "scan-coverage", "producer-contradiction", "producer-ambiguous", "producer-unknown", "pack-dependency-unevidenced", "pack-dependency-partial", "declaration-unqualified" };

    static GArr BuildUnknowns(State st)
    {
        var e = st.E;
        var list = new List<(string Kind, string Subject, string? Dimension, string Detail)>();

        foreach (var repo in st.RepoIds)
        {
            var structure = e.StructureView.GetValueOrDefault(repo);
            var scan = st.Coverage.GetValueOrDefault(repo);
            if (structure is null)
                list.Add(("structure-absent", repo, null, "no project or solution evidence - structure membership, per-project frameworks and closure attribution are unknown for this repo"));
            if (structure is { Solutions.Count: > 0 } s)
                list.Add(("solution-membership", repo, null, $"{s.Solutions.Count} solution(s) declared ({string.Join(", ", s.Solutions)}); project-to-solution membership is not evidenced by the scanner - the inventory is build-scope information only"));
            if (st.ClosureWhy.GetValueOrDefault(repo) is { } why) list.Add(("closure-coverage", repo, null, why)); // set by the same per-repo pass repos[] ran — the two can never disagree
            // declaration eligibility (contract §21): a package row whose operation the scanner could not
            // state emits no declared edge and no edit. The lost observation is reported here, so a
            // consumer never reads the missing edge as an absence of reference.
            var unqualified = e.UnqualifiedView.GetValueOrDefault(repo)?.Where(f => f.Format != "cpm").ToList();
            if (unqualified is { Count: > 0 })
                list.Add(("declaration-unqualified", repo, null, $"{unqualified.Count} package reference row(s) cannot establish consumption ({string.Join(", ", unqualified.Select(f => f.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))}) - the scan's project-file extractor did not distinguish PackageReference Include from Update, so no declared edge is emitted for them and no edit is derived; rescan with a qualifying extractor or rely on a resolved direct dependency"));
            if (scan is null)
                list.Add(("scan-coverage", repo, null, "no scan-coverage record exists for this repo - an observed edge still counts, an absent one proves nothing"));
            else if (scan.Status != "complete")
                // records of one repository that disagree are named as disagreeing: the reader is told
                // that the status beside it is the least favorable of several, not the only one
                list.Add(("scan-coverage", repo, null, (scan.Disagree
                    ? $"scan coverage records disagree for this repo ({string.Join(", ", scan.Statuses.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))}) over {scan.Records} record(s) - the least favorable is reported and every gap is kept: {scan.Gaps.Count} package-relevant gap(s)"
                    : $"scan coverage records {scan.Gaps.Count} package-relevant gap(s)") + " - an observed edge still counts, an absent one proves nothing"));
        }

        var byPackage = st.Producers.GroupBy(k => k.Pkg).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var id in new SortedSet<string>(byPackage.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var repos = byPackage[id].Select(k => k.Repo).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (repos.Count >= 2)
                list.Add(("producer-contradiction", SpellingOf(st, id), null, $"{repos.Count} repos claim this package ({string.Join(", ", repos)}) - every row is listed and nothing is chosen"));
        }
        foreach (var (repo, pkg) in st.Producers)
        {
            var f = st.Facts[Pk2(repo, pkg)];
            var subject = repo + "/" + f.Spelling;
            if (f.VersionAmbiguous)
                list.Add(("producer-ambiguous", subject, "version", $"the rows for this producer disagree on version ({string.Join(", ", f.Versions)}) - producedVersion is omitted, never guessed"));
            if (f.StatusAmbiguous)
                list.Add(("producer-ambiguous", subject, "publication-status", $"the rows for this producer disagree on publication status ({string.Join(", ", f.Statuses)}) - status reads unknown, never guessed"));
            const string Siblings = "the dependency of this package on its siblings is unknown, not none";
            if (f.PackStatus == "unknown")
                list.Add(("pack-dependency-unevidenced", subject, null, f.UnknownProjects.Count > 0 && f.UnknownProjects.Count < CountAttributed(st, repo, pkg)
                    ? $"{f.UnknownProjects.Count} producing project(s) carry no pack-dependency evidence ({string.Join(", ", f.UnknownProjects.OrderBy(x => x, StringComparer.Ordinal))}) - {Siblings}"
                    : "no claim names a producing project with pack-dependency evidence - " + Siblings));
            if (f.PackStatus == "partial")
                list.Add(("pack-dependency-partial", subject, null, $"pack-dependency evidence is partial - {f.Unresolved} reference(s) not attributed to a produced package and {f.Omitted} evidence row(s) or list entries bounded out by the scanner; the dependency set is incomplete"));
        }
        // consumed or referenced, produced nowhere, declared nowhere: no producer is known, none inferred
        foreach (var id in new SortedSet<string>(st.Consumed.Concat(st.Referenced), IgnoreCase))
            if (!st.Produced.Contains(id) && !st.Declared.Contains(id))
                list.Add(("producer-unknown", SpellingOf(st, id), null, "consumed or referenced, produced nowhere and declared nowhere in the evidence - no producer is known and none is inferred"));

        var arr = new GArr();
        // §12: (kind order, subject, dimension, detail) — one ordinal key. dimension sits between the
        // subject and the prose: it is what a consumer reads instead of the prose
        foreach (var u in list.OrderBy(u => Array.IndexOf(UnknownKinds, u.Kind)).ThenBy(u => u.Subject, StringComparer.Ordinal).ThenBy(u => u.Dimension ?? "", StringComparer.Ordinal).ThenBy(u => u.Detail, StringComparer.Ordinal))
        {
            var o = new GObj();
            o.Set("kind", u.Kind);
            o.Set("subject", u.Subject);
            o.Opt("dimension", u.Dimension); // producer-ambiguous alone: WHAT disagrees — a consumer holds the case without parsing detail
            if (u.Kind == "declaration-unqualified")
            {
                // WHICH packages sit behind unqualified rows, in their reported spelling — a consumer
                // holds the case without parsing detail (the same reason dimension exists)
                var ids = (e.UnqualifiedView.GetValueOrDefault(u.Subject) ?? []).Where(f => f.Format != "cpm").Select(f => f.PackageId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Select(id => SpellingOf(st, id)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                o.Set("packages", new GArr().Strs(ids));
            }
            o.Set("detail", u.Detail);
            arr.Add(o);
        }
        return arr;
    }

    static int CountAttributed(State st, string repo, string pkg) => ProjectsOf(st, repo, pkg).Count;
}
