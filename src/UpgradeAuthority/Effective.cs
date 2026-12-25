using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UpgradeAuthority;

// Which site a project's resolution of a package goes through, read from a checkout that was bound first
// (docs/contracts/ua-dependency-graph-v0.md §27). A literal reading of MSBuild, not an evaluation of it: ua
// reads what the files say, in the order MSBuild evaluates them, and refuses whatever it cannot read that
// way. Every rule below was measured against MSBuild and a real restore before it was written; where ua
// refuses, the reason names what it could not establish. Nothing here writes, and every file reaches the
// filesystem only through the checkout's reader.
internal static class Effective
{
    // The site a project resolves a package through: the element that sets the version in effect.
    internal sealed record Site(string Path, int Line, int ValueLine, string Kind, string Version)
    {
        public string At => $"{Path}:{Line}";
    }

    internal sealed class Verdict
    {
        public string Project = "";
        public Site? Site;       // the project resolves the package through this site
        public string? Why;      // ... or this is why that could not be established
        public bool Unreadable;  // and `Why` is because a file the decision reads was not read
        public string? Detail;   // the project resolves the package through no site: what the files show
    }

    // ---- what one file says, in document order ----
    internal class Node { public string File = ""; public int Line; }
    internal sealed class Element : Node
    {
        public string Item = "";      // PackageReference | PackageVersion | GlobalPackageReference
        public string Op = "";        // Include | Update | Remove
        public List<string> Ids = new();
        public string? Version; public int VersionLine;
        public string? VersionOverride; public int OverrideLine;
        public string? Condition;     // on the element or on an ancestor
        public bool InTarget;
        public bool Ambiguous;
    }
    internal sealed class ImportLine : Node { public string? Project; public bool HasSdk; public string? Condition; public bool InTarget; }
    internal sealed class Switch : Node { public string Value = ""; public string? Condition; public bool InTarget; }   // ManagePackageVersionsCentrally
    internal sealed class Parsed { public string Path = ""; public string? Sdk; public bool ImplicitImportsNamed; public bool Chooses; public List<Node> Nodes = new(); }

    // ---- per checkout, for the life of the run ----
    internal sealed class Index
    {
        public readonly BoundCheckout Checkout;
        public readonly List<string> Projects = new();   // every project file the checkout lists, ordinal order
        public readonly List<string> ListingGaps = new(); // what that listing could not know: another project may be behind each
        readonly Dictionary<string, Parsed?> files = new(Fs.Identity);
        readonly Dictionary<string, (string Why, bool Unreadable)> notRead = new(Fs.Identity);
        readonly Dictionary<(string, string), Verdict> verdicts = new();

        internal Index(BoundCheckout checkout)
        {
            Checkout = checkout;
            Projects.AddRange(checkout.AllProjectFiles());
            Projects.Sort(StringComparer.Ordinal);
            ListingGaps.AddRange(checkout.ProjectListingGaps());
        }

        // Every package the element naming `package` at `line` of `path` names — more than one for a semicolon list.
        internal IReadOnlyList<string> IdsAt(string path, int line, string package)
        {
            var file = Read(path, new State());
            return file?.Nodes.OfType<Element>().FirstOrDefault(n => n.Line == line && n.Ids.Any(id => string.Equals(id, package, StringComparison.OrdinalIgnoreCase)))?.Ids ?? [];
        }

        // Every element naming `package` that begins at `line` of `path`, as the checkout shows it — empty when the
        // file is not read, is not XML, or names nothing of the package there.
        internal List<Element> At(string path, int line, string package)
        {
            var file = Read(path, new State());
            return file?.Nodes.OfType<Element>().Where(n => n.Line == line && n.Ids.Any(id => string.Equals(id, package, StringComparison.OrdinalIgnoreCase))).ToList() ?? [];
        }

        // Every element naming `package` whose version or override VALUE stands at `line` of `path` — a metadata child
        // element on its own line — as `At` finds an element that begins there.
        internal List<Element> AtValue(string path, int line, string package)
        {
            var file = Read(path, new State());
            return file?.Nodes.OfType<Element>().Where(n => (n.VersionLine == line || n.OverrideLine == line) && n.Ids.Any(id => string.Equals(id, package, StringComparison.OrdinalIgnoreCase))).ToList() ?? [];
        }

        // A file of the checkout as ua reads it; null, with the reason, when it is not there, not the revision's, or not XML.
        internal Parsed? Read(string path, State state)
        {
            if (files.TryGetValue(path, out var known))
            {
                if (known is null) { state.Unreadable |= notRead[path].Unreadable; state.Why ??= notRead[path].Why; }
                return known;
            }
            var parsed = Parse(Checkout, path, out var why, out var unreadable);
            files[path] = parsed;
            if (parsed is null) { notRead[path] = (why!, unreadable); state.Unreadable |= unreadable; state.Why ??= why; }
            return parsed;
        }

        internal Verdict Of(string project, string package)
        {
            var key = (project, package.ToLowerInvariant());
            if (verdicts.TryGetValue(key, out var hit)) return hit;
            return verdicts[key] = Evaluate(this, project, package);
        }
    }

    internal sealed class State { public string? Why; public bool Unreadable; }

    static readonly ConditionalWeakTable<BoundCheckout, Index> indexes = new();

    // The SDKs measured to add no PackageReference to a project (SDK 10.0.302). A project on any other SDK
    // may receive package references ua cannot see.
    static readonly HashSet<string> BaseSdks = new(StringComparer.Ordinal)
    {
        "Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web", "Microsoft.NET.Sdk.Worker", "Microsoft.NET.Sdk.Razor", "Microsoft.NET.Sdk.BlazorWebAssembly",
    };

    internal static Index Of(BoundCheckout checkout) => indexes.GetValue(checkout, c => new Index(c));

    internal static bool IsProject(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    static string? Attr(XElement e, string name) => e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    static Parsed? Parse(BoundCheckout checkout, string path, out string? why, out bool unreadable)
    {
        var text = checkout.Read(path);
        why = null; unreadable = false;
        if (!text.Read)
        {
            unreadable = text.Why != SiteText.Missing;
            why = text.Why == SiteText.Missing ? $"the file does not exist in the checkout at the evidence revision" : $"not read — {text.Why}";
            return null;
        }
        XDocument doc;
        try { doc = XDocument.Parse(text.Text!, LoadOptions.SetLineInfo); }
        catch (XmlException ex) { why = $"the file is not well-formed XML ({ex.Message.Split('\n')[0]})"; return null; }
        var file = new Parsed { Path = path, Sdk = doc.Root is null ? null : Attr(doc.Root, "Sdk") };
        void Walk(XElement el, bool inTarget, string? condition)
        {
            var own = Attr(el, "Condition");
            var cond = own ?? condition;
            var inT = inTarget || el.Name.LocalName == "Target";
            var line = el is IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : 0;
            switch (el.Name.LocalName)
            {
                case "Import":
                    file.Nodes.Add(new ImportLine { File = path, Line = line, Project = Attr(el, "Project"), HasSdk = el.Attributes().Any(a => a.Name.LocalName == "Sdk"), Condition = cond, InTarget = inT });
                    break;
                case "PackageReference":
                case "PackageVersion":
                case "GlobalPackageReference":
                {
                    var include = Attr(el, "Include"); var update = Attr(el, "Update"); var remove = Attr(el, "Remove");
                    var element = new Element
                    {
                        File = path, Line = line, Item = el.Name.LocalName, Condition = cond, InTarget = inT,
                        Op = include is not null ? "Include" : update is not null ? "Update" : remove is not null ? "Remove" : "",
                        Ids = (include ?? update ?? remove ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
                    };
                    // a metadata value may be an attribute or a child element; the site is where the value stands
                    foreach (var name in new[] { "Version", "VersionOverride" })
                    {
                        var attribute = Attr(el, name);
                        var children = el.Elements().Where(x => x.Name.LocalName == name).ToList();
                        if (children.Count > 1 || children.Any(x => attribute is not null || x.HasAttributes || x.HasElements))
                            element.Ambiguous = true;
                        if (attribute is not null)
                        {
                            if (name == "Version") { element.Version = attribute; element.VersionLine = line; }
                            else { element.VersionOverride = attribute; element.OverrideLine = line; }
                            continue;
                        }
                        var child = children.FirstOrDefault();
                        if (child is not null)
                        {
                            var value = child.Value.Trim();
                            var childLine = child is IXmlLineInfo cli && cli.HasLineInfo() ? cli.LineNumber : line;
                            if (name == "Version") { element.Version = value; element.VersionLine = childLine; }
                            else { element.VersionOverride = value; element.OverrideLine = childLine; }
                        }
                    }
                    file.Nodes.Add(element);
                    break;
                }
                case "ManagePackageVersionsCentrally":
                    file.Nodes.Add(new Switch { File = path, Line = line, Value = el.Value.Trim(), Condition = cond, InTarget = inT });
                    break;
                case "Choose": // its branches are chosen by conditions ua does not read: what is in effect below one is not established
                    if (!inT) file.Chooses = true; // a Choose inside a Target runs only with its target
                    break;
                case "Sdk":
                case "CentralPackageVersionOverrideEnabled":
                case "DirectoryBuildPropsPath":
                case "DirectoryBuildTargetsPath":
                case "DirectoryPackagesPropsPath":
                case "ImportDirectoryBuildProps":
                case "ImportDirectoryBuildTargets":
                case "ImportDirectoryPackagesProps":
                    file.ImplicitImportsNamed = true; // the project decides what MSBuild imports for it
                    break;
            }
            foreach (var child in el.Elements()) Walk(child, inT, cond);
        }
        if (doc.Root is not null) Walk(doc.Root, false, null);
        return file;
    }

    // the version a project resolves a package through — or why that is not established
    static Verdict Evaluate(Index index, string project, string package)
    {
        var checkout = index.Checkout;
        var state = new State();
        var v = new Verdict { Project = project };
        Verdict Refuse(string why) { state.Why ??= why; v.Why = state.Why; v.Unreadable = state.Unreadable; return v; }

        var file = index.Read(project, state);
        if (file is null) return Refuse($"the project file — {state.Why}");
        if (file.Sdk is { } sdk && !BaseSdks.Contains(sdk))
            return Refuse($"the project uses an SDK ua does not read ({sdk}): the packages it adds are not established");
        if (file.ImplicitImportsNamed)
            return Refuse("the project names ImportDirectoryBuildProps, ImportDirectoryBuildTargets or ImportDirectoryPackagesProps: which files MSBuild imports for it is not established");
        if (file.Chooses)
            return Refuse("the project file uses Choose: which of its branches is in effect is not established");

        // ---- the surface, in evaluation order ----
        // 1. the nearest Directory.Build.props, imported before the project's own content
        var props = Nearest(index, state, DirOf(project), "Directory.Build.props");
        if (state.Why is not null) return Refuse($"Directory.Build.props above the project — {state.Why}");
        Parsed? propsFile = null;
        if (props is not null) { propsFile = index.Read(props, state); if (propsFile is null) return Refuse($"Directory.Build.props above the project ({props}) — {state.Why}"); }
        // 2. the governing Directory.Packages.props: the nearest one, and only that one
        var pins = Nearest(index, state, DirOf(project), "Directory.Packages.props");
        if (state.Why is not null) return Refuse($"Directory.Packages.props above the project — {state.Why}");
        Parsed? pinsFile = null;
        if (pins is not null) { pinsFile = index.Read(pins, state); if (pinsFile is null) return Refuse($"Directory.Packages.props above the project ({pins}) — {state.Why}"); }

        // ---- the item, the pin, as the files state them in that order ----
        var item = new Metadata(); var pin = new Metadata(); Element? global = null; bool cpm = false;
        string? updateOfNothing = null; string? declarationInTarget = null;
        var stack = new HashSet<string>(Fs.Identity) { project };
        bool Follow(ImportLine import)
        {
            if (import.InTarget) return true; // evaluated only when its target runs: never where packages are restored
            if (import.Condition is not null) { state.Why = $"{import.File}:{import.Line}: a conditional import cannot be followed"; return false; }
            if (import.HasSdk) { state.Why = $"{import.File}:{import.Line}: an import through an SDK attribute is not read"; return false; }
            var target = ResolveImport(import, out var why);
            if (target is null) { state.Why = $"{import.File}:{import.Line}: an import ua cannot follow ({import.Project}) — {why}"; return false; }
            if (!stack.Add(target)) { state.Why = $"{import.File}:{import.Line}: an import cycle ({target})"; return false; }
            var imported = index.Read(target, state);
            if (imported is null) { state.Why = $"{import.File}:{import.Line}: an import that is not in the checkout at the evidence revision ({target}) — {state.Why}"; return false; }
            if (!Plain(imported, "an import")) { state.Why = $"{import.File}:{import.Line}: {state.Why} ({target})"; return false; }
            var followed = Read(imported);
            stack.Remove(target);
            return followed;
        }
        bool Read(Parsed at)
        {
            if (at.ImplicitImportsNamed || (at != file && at.Sdk is not null))
            {
                state.Why = $"{at.Path}: custom implicit imports or SDK selection cannot be established";
                return false;
            }
            foreach (var node in at.Nodes)
            {
                if (node is ImportLine import) { if (!Follow(import)) return false; continue; }
                if (node is Switch sw)
                {
                    if (sw.InTarget) continue;
                    if (sw.Condition is not null) { state.Why = $"{sw.File}:{sw.Line}: central package management is switched conditionally — whether it is on is not established"; return false; }
                    if (sw.Value is not ("true" or "false")) { state.Why = $"{sw.File}:{sw.Line}: ManagePackageVersionsCentrally is not a literal true or false"; return false; }
                    cpm = sw.Value == "true";
                    continue;
                }
                var e = (Element)node;
                if (!e.InTarget && e.Ids.Any(id => NotLiteral(id) || id.Contains('*') || id.Contains('?')))
                { state.Why = $"{e.File}:{e.Line}: a computed package identity cannot be established"; return false; }
                if (!e.Ids.Any(id => string.Equals(id, package, StringComparison.OrdinalIgnoreCase))) continue;
                if (!e.InTarget && e.Ambiguous)
                { state.Why = $"{e.File}:{e.Line}: conditional or ambiguous version metadata"; return false; }
                if (e.Item != "PackageReference" && !string.Equals(e.File, pins ?? "", Fs.TextCompare)) continue; // a pin counts only in the governing file
                if (e.InTarget)
                {
                    if (e.Item == "PackageReference" && e.Op == "Include") declarationInTarget ??= $"{e.File}:{e.Line}";
                    continue; // an item inside a Target is not in effect where packages are restored
                }
                if (e.Condition is not null)
                { state.Why = $"the package's {e.Op} at {e.File}:{e.Line} is conditional (Condition=\"{e.Condition}\") — whether it is in effect is not established"; return false; }
                if (NotLiteral(e.Version) || NotLiteral(e.VersionOverride))
                { state.Why = $"the package's version at {e.File}:{e.Line} is not a literal"; return false; }
                switch (e)
                {
                    case { Item: "PackageReference", Op: "Include" }:
                        if (item.Declared is not null)
                        {
                            state.Why = $"the package is declared twice in the project's evaluation ({item.Declared.File}:{item.Declared.Line}, {e.File}:{e.Line}): MSBuild keeps both items and NuGet resolves from the lowest declared version (NU1504) — no single site is the one the project resolves through";
                            return false;
                        }
                        item.Declared = e; item.Take(e);
                        break;
                    case { Item: "PackageReference", Op: "Update" }:
                        if (item.Declared is null) updateOfNothing = $"{e.File}:{e.Line}";
                        else item.Take(e);
                        break;
                    case { Item: "PackageReference", Op: "Remove" }:
                        state.Why = $"the package is removed in the project's evaluation ({e.File}:{e.Line})";
                        return false;
                    case { Item: "PackageVersion", Op: "Include" }:
                        if (pin.Declared is not null)
                        {
                            state.Why = $"the package is pinned twice in {e.File} ({pin.Declared.File}:{pin.Declared.Line}, {e.File}:{e.Line}): NuGet keeps both and takes the lowest (NU1506)";
                            return false;
                        }
                        pin.Declared = e; pin.Take(e);
                        break;
                    case { Item: "PackageVersion", Op: "Update" }:
                        if (pin.Declared is not null) pin.Take(e);
                        break;
                    case { Item: "GlobalPackageReference", Op: "Include" }:
                        if (global is not null) { state.Why = $"the package is a global reference twice in {e.File}"; return false; }
                        global = e;
                        break;
                    default:
                        state.Why = $"a {e.Item} element at {e.File}:{e.Line} states no operation ua can read";
                        return false;
                }
            }
            return true;
        }
        // 3. Directory.Build.props, the governing pin file, then the project with the imports it makes where it makes them
        bool Plain(Parsed at, string what)
        {
            if (!at.Chooses) return true;
            state.Why = $"{what} ({at.Path}) uses Choose: which of its branches is in effect is not established";
            return false;
        }
        if (propsFile is not null && (!Plain(propsFile, "Directory.Build.props above the project") || !Read(propsFile))) return Refuse(state.Why!);
        if (pinsFile is not null && (!Plain(pinsFile, "Directory.Packages.props above the project") || !Read(pinsFile))) return Refuse(state.Why!);
        if (!Plain(file, "the project file") || !Read(file)) return Refuse(state.Why!);
        // MSBuild discovers one targets file. Parent targets require an explicit import.
        var candidate = Nearest(index, state, DirOf(project), "Directory.Build.targets");
        if (state.Why is not null) return Refuse($"Directory.Build.targets above the project — {state.Why}");
        if (candidate is not null)
        {
            var targets = index.Read(candidate, state);
            if (targets is null) return Refuse($"Directory.Build.targets above the project ({candidate}) — {state.Why}");
            if (!Plain(targets, "Directory.Build.targets above the project") || !Read(targets)) return Refuse(state.Why!);
        }
        state.Why = null;

        // ---- which element sets the version in effect ----
        if (item.Declared is not null)
        {
            if (item.OverrideAt is { } o) { v.Site = new Site(o.File, o.Line, o.OverrideLine, "E3", item.Override!); return v; }
            if (item.VersionAt is { } ver)
            {
                if (cpm) return Refuse($"the reference carries a Version under central package management ({ver.File}:{ver.VersionLine}) — restore refuses it (NU1008)");
                v.Site = new Site(ver.File, ver.Line, ver.VersionLine, "E1", item.Version!);
                return v;
            }
            if (!cpm) return Refuse("the reference states no version and central package management is off — restore has nothing to resolve");
            if (pin.VersionAt is { } p) { v.Site = new Site(p.File, p.Line, p.VersionLine, "E2", pin.Version!); return v; }
            return Refuse($"the reference states no version and the governing pin file ({pins ?? "there is none"}) does not pin the package — restore fails (NU1010)");
        }
        if (cpm && global is { } g)
        {
            if (string.IsNullOrEmpty(g.Version)) return Refuse($"the global reference at {g.File}:{g.Line} states no version");
            v.Site = new Site(g.File, g.Line, g.VersionLine, "E2", g.Version);
            return v;
        }
        v.Detail = updateOfNothing is null ? null
            : $"no declaration of the package is in effect where the Update at {updateOfNothing} is evaluated" + (declarationInTarget is null ? "" : $" — its only declaration ({declarationInTarget}) is inside a Target, which is not evaluated where packages are restored");
        return v;
    }

    // Version and VersionOverride as the evaluation leaves them, and the element each was last set at. An empty value clears.
    sealed class Metadata
    {
        public Element? Declared;
        public string? Version; public Element? VersionAt;
        public string? Override; public Element? OverrideAt;
        public void Take(Element e)
        {
            if (e.Version is not null) { Version = e.Version.Length > 0 ? e.Version : null; VersionAt = e.Version.Length > 0 ? e : null; }
            if (e.VersionOverride is not null) { Override = e.VersionOverride.Length > 0 ? e.VersionOverride : null; OverrideAt = e.VersionOverride.Length > 0 ? e : null; }
        }
    }

    static bool NotLiteral(string? value) => value is not null && (value.Contains("$(", StringComparison.Ordinal) || value.Contains("@(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal));

    // The file an Import names, repository-relative; null, with the reason, for anything but a literal path
    // (optionally written from the importing file's own directory).
    static string? ResolveImport(ImportLine import, out string? why)
    {
        why = null;
        var text = import.Project?.Trim();
        if (string.IsNullOrEmpty(text)) { why = "it names no file"; return null; }
        if (text.StartsWith('/') || text.StartsWith('\\') || text.Contains(':')) { why = "it is not repository-relative"; return null; }
        if (text.Contains('*') || text.Contains('?')) { why = "it is a wildcard"; return null; }
        const string here = "$(MSBuildThisFileDirectory)";
        var spelled = new StringBuilder();
        var from = DirOf(import.File); // MSBuild resolves a relative Import against the importing file's directory
        if (from.Length > 0) spelled.Append(from).Append('/');
        for (var i = 0; i < text.Length; i++)
        {
            if (text.AsSpan(i).StartsWith(here, StringComparison.Ordinal))
            {
                if (i > 0) { why = "it is a property, item or metadata expression"; return null; } // only a leading one is a directory prefix, and it is the importing file's own
                i += here.Length - 1;
            }
            else if (text[i] is '$' or '@' or '%') { why = "it is a property, item or metadata expression"; return null; }
            else spelled.Append(text[i] == '\\' ? '/' : text[i]);
        }
        var segments = new List<string>();
        foreach (var segment in spelled.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..") { if (segments.Count == 0) { why = "it leaves the checkout"; return null; } segments.RemoveAt(segments.Count - 1); continue; }
            segments.Add(segment);
        }
        return string.Join('/', segments);
    }

    // The nearest file of a name at or above a directory; null when there is none. `state` carries why when one is there and not readable.
    static string? Nearest(Index index, State state, string dir, string name)
    {
        for (var at = dir; ; at = DirOf(at))
        {
            var candidate = at.Length == 0 ? name : at + "/" + name;
            var text = index.Checkout.Read(candidate);
            if (text.Read) return candidate;
            if (text.Why != SiteText.Missing) { state.Unreadable = true; state.Why = "not read — " + text.Why; return null; }
            if (at.Length == 0) return null;
        }
    }



    static string DirOf(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : path[..i];
    }
}
