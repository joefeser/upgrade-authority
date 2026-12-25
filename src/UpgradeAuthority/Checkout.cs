using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UpgradeAuthority;

// What ua may read in a checkout, and the one way to get it. A path that came from evidence is never
// joined, checked or opened by the caller: it is resolved here first — repository-relative, normalized,
// every link resolved, and inside the checkout — and only then does anything reach the filesystem.
// One object exists per run and it is created only by CheckoutBinding.Bind, so nothing reads a checkout
// before that checkout has been shown to be the repository, at the revision, the evidence describes.
// Every file it hands out is verified against that revision: in a git checkout it is part of HEAD and
// equal to it, in a snapshot it is listed and digest-equal. Paths are data: nothing about their
// spelling is assumed (docs/contracts/ua-dependency-graph-v0.md §24).

internal static class Fs
{
    // Identity follows FILESYSTEM semantics: a case-insensitive Windows or macOS checkout makes
    // src/App.csproj and SRC/APP.CSPROJ one file.
    public static readonly StringComparer Identity = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static readonly StringComparison TextCompare = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

internal interface ICheckoutFiles
{
    bool DirectoryExists(string absolutePath);
    bool FileExists(string absolutePath);
    byte[]? ReadAllBytes(string absolutePath);                                       // null when the file is not there
    IEnumerable<string> ProjectFiles(string absoluteDirectory);                      // every project file below a directory; bin, obj and links skipped
    void WriteAllText(string absolutePath, string text);
    string? LinkTarget(string absolutePath);                                           // raw target, including dangling links; null for non-links
    // What `ProjectFiles` could not know, so that a caller who needs EVERY project can see it: a directory that
    // could not be enumerated, a link that was not followed. Empty when the listing is whole.
    IEnumerable<string> ProjectListingGaps(string absoluteDirectory) => [];
}

internal sealed class RealCheckoutFiles : ICheckoutFiles
{
    public bool DirectoryExists(string absolutePath) => Directory.Exists(absolutePath);
    public bool FileExists(string absolutePath) => File.Exists(absolutePath);
    public byte[]? ReadAllBytes(string absolutePath) => File.Exists(absolutePath) ? File.ReadAllBytes(absolutePath) : null;
    public void WriteAllText(string absolutePath, string text) => File.WriteAllText(absolutePath, text, new UTF8Encoding(false));
    public string? LinkTarget(string absolutePath)
    {
        try
        {
            return new FileInfo(absolutePath).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    public IEnumerable<string> ProjectFiles(string absoluteDirectory) => Walk(absoluteDirectory, null);
    public IEnumerable<string> ProjectListingGaps(string absoluteDirectory)
    {
        var gaps = new List<string>();
        foreach (var _ in Walk(absoluteDirectory, gaps)) { }
        return gaps;
    }

    // `gaps` (when given) receives what the walk left out without being able to know it empty. bin, obj and hidden
    // directories are left out by rule and are not gaps; a link or an unreadable directory is.
    static IEnumerable<string> Walk(string absoluteDirectory, List<string>? gaps)
    {
        string Rel(string absolute) => Path.GetRelativePath(absoluteDirectory, absolute).Replace(Path.DirectorySeparatorChar, '/');
        var pending = new Stack<string>();
        pending.Push(absoluteDirectory);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            DirectoryInfo di;
            try { di = new DirectoryInfo(dir); }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException) { gaps?.Add(Rel(dir) + " — its path cannot be read (" + ex.GetType().Name + ")"); continue; }
            if (di.LinkTarget is not null) { gaps?.Add(Rel(dir) + " is a link and was not followed"); continue; } // a linked directory leads somewhere else: never followed
            if (!di.Exists) continue;
            IEnumerable<FileSystemInfo> entries;
            try { entries = di.EnumerateFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { gaps?.Add(Rel(dir) + " could not be enumerated (" + ex.GetType().Name + ")"); continue; }
            foreach (var e in entries)
            {
                var project = e.Name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);
                if (e.LinkTarget is not null)
                {
                    if (e is DirectoryInfo || project) gaps?.Add(Rel(e.FullName) + " is a link and was not followed");
                    continue;
                }
                if (e is DirectoryInfo sub)
                {
                    if (sub.Name is "bin" or "obj" || (sub.Attributes & FileAttributes.Hidden) != 0) continue;
                    pending.Push(sub.FullName);
                }
                else if (e is FileInfo f && project)
                    yield return f.FullName;
            }
        }
    }
}

// The text of one file in the checkout, or why it was not read.
internal readonly record struct SiteText(string? Text, string? Why)
{
    public const string Missing = "does not exist in the checkout";
    public bool Read => Text is not null;
    public string[] Lines => Text is null ? [] : Text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray() is var all && all.Length > 0 && all[^1].Length == 0 ? all[..^1] : all;
}

internal sealed class BoundCheckout
{
    public string Root { get; }                 // canonical: every link in the checkout's own path resolved
    public string Repo { get; }
    public string Revision { get; }
    public string How { get; }
    public bool Verified { get; }               // repository and revision bound; false only for a containment-only reader
    public bool Immutable => listed is not null; // a snapshot binding: read, never written
    readonly ICheckoutFiles files;
    readonly IReadOnlyDictionary<string, string>? listed;   // a snapshot binding: the files that make up the snapshot, by digest
    readonly Func<string, string?>? partOfRevision;         // a git binding: a repository-relative path is part of HEAD and equal to it, or why not
    readonly Dictionary<string, SiteText> cache = new(Fs.Identity);

    internal BoundCheckout(string root, string repo, string revision, string how, bool verified, ICheckoutFiles files, IReadOnlyDictionary<string, string>? listed = null, Func<string, string?>? partOfRevision = null)
    { Root = root; Repo = repo; Revision = revision; How = how; Verified = verified; this.files = files; this.listed = listed; this.partOfRevision = partOfRevision; }

    // A reader that only contains. For a caller that has no revision to verify against yet; it grants nothing else.
    internal static BoundCheckout Contained(string dir, ICheckoutFiles? files = null)
    {
        files ??= new RealCheckoutFiles();
        return new BoundCheckout(Canonicalize(Path.GetFullPath(dir), files) ?? throw new InvalidOperationException("unresolved checkout root"), "", "", "containment only (no revision verified)", false, files);
    }

    // Resolve a path that came from evidence. Null when it is refused; nothing is read either way.
    public (string? Absolute, string? Why) Resolve(string? evidencePath)
    {
        if (string.IsNullOrWhiteSpace(evidencePath)) return (null, "the path is empty");
        if (evidencePath!.Any(char.IsControl)) return (null, "the path contains control characters");
        var unified = evidencePath.Replace('\\', '/');       // either separator is a separator here: `..\x` is `../x`
        if (unified.StartsWith('/')) return (null, "the path is absolute");
        if (unified.Contains(':') && (OperatingSystem.IsWindows() || unified.IndexOf('/') < 0 || unified.IndexOf(':') < unified.IndexOf('/'))) return (null, "the path names a drive or a stream");
        var segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == "." || s == "..")) return (null, "the path is not a normalized repository-relative path");
        if (segments.Any(s => s.EndsWith(' ') || s.EndsWith('.'))) return (null, "the path has a segment a filesystem would spell differently");
        var absolute = Canonicalize(Path.Combine(Root, Path.Join(segments)), files, Root);
        if (absolute is null || !Holds(Root, absolute)) return (null, "the path resolves outside the checkout");
        return (absolute, null);
    }

    public bool Holds(string absolutePath) => Holds(Root, absolutePath);
    static bool Holds(string root, string path) => Fs.Identity.Equals(path, root) || path.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, Fs.TextCompare);

    // Read one file through the boundary. A refused, missing or unverified file is never a read.
    public SiteText Read(string? evidencePath)
    {
        var (absolute, why) = Resolve(evidencePath);
        if (absolute is null) return new(null, why);
        if (cache.TryGetValue(absolute, out var hit)) return hit;
        SiteText text;
        var rel = Path.GetRelativePath(Root, absolute).Replace(Path.DirectorySeparatorChar, '/');
        if (listed is not null)
        {
            if (!listed.TryGetValue(rel, out var digest)) text = files.FileExists(absolute) ? new(null, "is in the checkout but not part of the verified snapshot") : new(null, SiteText.Missing);
            else if (!files.FileExists(absolute)) text = new(null, SiteText.Missing);
            else
            {
                var bytes = files.ReadAllBytes(absolute);
                var actual = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                text = actual == digest.ToLowerInvariant() ? Decode(bytes!) : new(null, "differs from the verified snapshot");
            }
        }
        else if (partOfRevision is not null)
        {
            if (!files.FileExists(absolute)) text = new(null, SiteText.Missing);
            else if (partOfRevision(rel) is string unverified) text = new(null, unverified);
            else
            {
                var bytes = files.ReadAllBytes(absolute);
                text = bytes is null ? new(null, SiteText.Missing) : Decode(bytes);
            }
        }
        else
        {
            var bytes = files.FileExists(absolute) ? files.ReadAllBytes(absolute) : null;
            text = bytes is null ? new(null, SiteText.Missing) : Decode(bytes);
        }
        cache[absolute] = text;
        return text;
    }

    public string[] Lines(string? evidencePath) => Read(evidencePath).Lines;

    // Every project file in the checkout, as repository-relative paths: the projects a shared site may govern.
    // Whether the listing could know them all is a separate question — ProjectListingGaps.
    public IReadOnlyList<string> AllProjectFiles()
    {
        if (listed is not null) // a snapshot is exactly its listed files
            return listed.Keys.Where(IsProject).Order(StringComparer.Ordinal).ToList();
        return files.ProjectFiles(Root).Select(p => Path.GetRelativePath(Root, p).Replace(Path.DirectorySeparatorChar, '/')).ToList();
    }

    // What the listing of project files could not know (see ICheckoutFiles.ProjectListingGaps). A snapshot is
    // exactly its listed files, so it has none.
    public IReadOnlyList<string> ProjectListingGaps()
    {
        if (listed is not null) return [];
        return files.ProjectListingGaps(Root).Select(g => g.Replace(Path.DirectorySeparatorChar, '/')).ToList();
    }

    // Every project file below a directory of the checkout, as repository-relative paths.
    public IReadOnlyList<(string? Relative, string Why)> ProjectFilesUnder(string? evidenceDirectory)
    {
        var (absolute, why) = Resolve(evidenceDirectory);
        if (absolute is null) return new List<(string?, string)> { (null, why!) };
        if (listed is not null)
        {
            // a snapshot is exactly its listed files: a project the snapshot does not list is not known to exist
            var prefix = Path.GetRelativePath(Root, absolute).Replace(Path.DirectorySeparatorChar, '/');
            return listed.Keys.Where(k => k.StartsWith(prefix.Length == 0 ? "" : prefix + "/", StringComparison.Ordinal) && IsProject(k)).Select(k => ((string?)k, "")).ToList();
        }
        return files.ProjectFiles(absolute).Select(p => ((string?)Path.GetRelativePath(Root, p).Replace(Path.DirectorySeparatorChar, '/'), "")).ToList();
    }

    static bool IsProject(string rel) => rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    // The one write. The path must be one this reader resolved; the caller passes what Resolve returned.
    public void Write(string absolutePath, string text)
    {
        if (!Holds(absolutePath)) throw new InvalidOperationException("a write outside the checkout was requested");
        if (listed is not null) throw new InvalidOperationException("a verified snapshot is not written to");
        files.WriteAllText(absolutePath, text);
        cache.Remove(absolutePath);
    }

    public string Relative(string absolutePath) => Path.GetRelativePath(Root, absolutePath).Replace(Path.DirectorySeparatorChar, '/');

    static SiteText Decode(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new SiteText(reader.ReadToEnd(), null);
    }

    // IsPathFullyQualified classifies prefixes; it does not guarantee a complete volume.
    // Inspect only the parsed root: a later component must never supply a missing share.
    internal static bool CompleteWindowsVolume(string volume)
    {
        static bool Drive(string s) => s.Length == 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '\\';
        static bool Share(string s)
        {
            static bool Name(string part) => part.Trim() is not ("" or "." or "..")
                && !part.Any(c => c < ' ' || c is '\\' or '/' or ':' or '?' or '*' or '"' or '<' or '>' or '|');
            var separator = s.IndexOf('\\');
            return separator > 0 && Name(s[..separator]) && Name(s[(separator + 1)..]);
        }

        if (volume.StartsWith(@"\\?\", StringComparison.Ordinal) || volume.StartsWith(@"\\.\", StringComparison.Ordinal)
            || volume.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            var device = volume[4..];
            if (device.StartsWith(@"UNC\", StringComparison.Ordinal)) return Share(device[4..]);
            if (Drive(device)) return true;
            if (!device.StartsWith("Volume", StringComparison.OrdinalIgnoreCase) || !device.EndsWith('\\')) return false;
            // TryParseExact still trims padding and accepts some noncanonical numeric spellings.
            var token = device[6..^1];
            return Guid.TryParseExact(token, "B", out var id) && token.Equals(id.ToString("B"), StringComparison.OrdinalIgnoreCase);
        }
        return Drive(volume) || (volume.StartsWith(@"\\", StringComparison.Ordinal) && Share(volume[2..]));
    }

    // Resolve every component's links (chained included), top-down: a link on an ancestor escapes a check of
    // the final file alone. With a boundary the walk starts at the boundary — its own path is canonical — and
    // stops the moment a link leaves it: nothing beyond is probed.
    internal static string? Canonicalize(string absolute, ICheckoutFiles files, string? boundary = null)
    {
        if (boundary is not null)
        {
            if (!Holds(boundary, absolute)) return null;
            // A link target can itself have a linked parent. Walk it from the boundary again.
            var pending = new Queue<string>(absolute[boundary.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
            var at = boundary;
            var hops = 0;
            while (pending.TryDequeue(out var segment))
            {
                var next = Path.Combine(at, segment);
                var target = files.LinkTarget(next);
                if (target is null) { at = next; continue; }
                // Lexically collapsing a parent step can hide a preceding linked directory.
                if (++hops > 40 || target.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..")) return null;
                target = Path.GetFullPath(target, at);
                if (!Holds(boundary, target)) return null;
                pending = new Queue<string>(target[boundary.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Concat(pending));
                at = boundary;
            }
            return at;
        }
        if (!Path.IsPathFullyQualified(absolute)) return null;
        static string[] Parts(string path) => path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        // The string overload normalizes separators; never use that length to slice raw input.
        static string? TakeRoot(ref string path)
        {
            var raw = Path.GetPathRoot(path.AsSpan());
            if (raw.IsEmpty) return null;
            var volume = raw.ToString().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows() && !CompleteWindowsVolume(volume)) return null;
            path = path[raw.Length..];
            return volume;
        }
        var cur = TakeRoot(ref absolute);
        if (cur is null) return null;
        var remaining = new Queue<string>(Parts(absolute));
        var followed = 0;
        while (remaining.TryDequeue(out var part))
        {
            // Resolve a raw target before consuming either its parent steps or the caller's suffix.
            if (part == ".") continue;
            if (part == "..") { cur = Path.GetDirectoryName(cur) ?? cur; continue; }
            var next = Path.Join(cur, part);
            var link = files.LinkTarget(next);
            if (link is null) { cur = next; continue; }
            if (++followed > 40 || link.Length == 0) return null;
            if (Path.IsPathRooted(link))
            {
                if (Path.IsPathFullyQualified(link)) cur = TakeRoot(ref link);
                else if (OperatingSystem.IsWindows() && link[0] is '/' or '\\')
                    cur = Path.GetPathRoot(cur); // volume-relative, unlike C:repo
                else return null;
                if (cur is null) return null;
            }
            remaining = new Queue<string>(Parts(link).Concat(remaining));
        }
        return cur;
    }
}

// One commit of a git repository, read through its object database: no working tree is consulted and
// nothing is written. A path is an entry of that commit's tree or it is nothing — a link is an entry
// whose text is a path ua does not follow. Text is read as UTF-8; bytes that are not text do not pass
// the site verifier, so a file is never edited on a misreading.
internal sealed class GitTreeFiles : ICheckoutFiles
{
    readonly string root; readonly string dir; readonly string commit; readonly IGitProbe git;
    internal GitTreeFiles(string root, string dir, string commit, IGitProbe git) { this.root = root; this.dir = dir; this.commit = commit; this.git = git; }

    // (mode, type) of the entry at a path below the root, or null when the commit holds no entry there
    (string Mode, string Type)? Entry(string absolutePath)
    {
        var rel = Path.GetRelativePath(root, absolutePath).Replace(Path.DirectorySeparatorChar, '/');
        if (rel == "." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return null;
        var (rc, out_) = git.Run(dir, "ls-tree", commit, "--", ":(top,literal)" + rel); // a name, never a pattern
        if (rc != 0) return null;
        var line = out_.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.EndsWith("\t" + rel, StringComparison.Ordinal)) ?? "";
        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries); // mode SP type SP object TAB path
        return parts.Length >= 4 ? (parts[0], parts[1]) : null;
    }
    public bool DirectoryExists(string absolutePath) => Entry(absolutePath) is { Type: "tree" };
    public bool FileExists(string absolutePath) => Entry(absolutePath) is { Type: "blob", Mode: "100644" or "100755" };
    public byte[]? ReadAllBytes(string absolutePath)
    {
        var rel = Path.GetRelativePath(root, absolutePath).Replace(Path.DirectorySeparatorChar, '/');
        if (!FileExists(absolutePath)) return null;
        var (rc, text) = git.Run(dir, "cat-file", "blob", commit + ":" + rel);
        return rc == 0 ? Encoding.UTF8.GetBytes(text) : null;
    }
    public IEnumerable<string> ProjectFiles(string absoluteDirectory)
    {
        var prefix = Path.GetRelativePath(root, absoluteDirectory).Replace(Path.DirectorySeparatorChar, '/');
        var (rc, names) = git.Run(dir, ListingArgs("ls-tree", "-r", "--name-only", commit, prefix));
        if (rc != 0) yield break;
        foreach (var name in names.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
    }
    // the whole tree, or one directory of it: no pathspec for the whole tree (git refuses an empty one), a literal name for a directory
    static string[] ListingArgs(string head, string flag, string form, string commit, string prefix)
    {
        var args = new List<string> { head, flag, form, commit };
        if (prefix != ".") args.AddRange(["--", ":(top,literal)" + prefix]); // a directory's name, never a pattern
        return args.ToArray();
    }
    public void WriteAllText(string absolutePath, string text) => throw new InvalidOperationException("a commit's tree is not written to");
    public string? LinkTarget(string absolutePath) => null;
    public IEnumerable<string> ProjectListingGaps(string absoluteDirectory)
    {
        var prefix = Path.GetRelativePath(root, absoluteDirectory).Replace(Path.DirectorySeparatorChar, '/');
        var (rc, rows) = git.Run(dir, ListingArgs("ls-tree", "-r", "-z", commit, prefix));
        if (rc != 0) { yield return "the commit's tree could not be listed (git ls-tree exited " + rc + ")"; yield break; }
        foreach (var row in rows.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // mode SP type SP object TAB path: 120000 is a link, 160000 a submodule's commit — neither is read through
            var parts = row.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (parts[0] == "120000") yield return string.Join('\t', parts.Skip(3)) + " is a link and was not followed";
            else if (parts[0] == "160000") yield return string.Join('\t', parts.Skip(3)) + " is a submodule and was not read";
        }
    }
}

internal interface IGitProbe
{
    (int Rc, string Out) Run(string dir, params string[] args);
}

internal sealed class GitProbe : IGitProbe
{
    public (int Rc, string Out) Run(string dir, params string[] args)
    {
        // fsmonitor off: a repository's own configuration must not name a program for `status` to run.
        // The caller's GIT_* variables are not inherited: they could point these commands at another repository.
        // (A path reaches git only as a `:(top,literal,icase)` pathspec — see PartOfHead — never as a pattern.)
        var psi = new ProcessStartInfo("git", new[] { "--no-optional-locks", "-c", "core.fsmonitor=false", "-C", dir }.Concat(args))
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToList()) psi.Environment.Remove(key);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }
}

// Binding: the checkout is the repository the evidence describes, at the revision the evidence was taken,
// with nothing relevant changed since. Until that holds nothing in it is read.
internal static class CheckoutBinding
{
    internal const string SnapshotFileName = ".ua-snapshot.json";

    // `repoOfOrigin`: the one evidence repository an origin address names. `repoNamed`: the one an evidence
    // key names. `revisionOf`: the one revision a repository's evidence was taken at. Each is null when the
    // evidence does not answer it, or answers it more than one way.
    internal static (BoundCheckout? Checkout, string? Why) Bind(string dir, Func<string, string?> repoOfOrigin, Func<string, string?> repoNamed, Func<string, (string? Revision, string Why)> revisionOf, IGitProbe? git = null, ICheckoutFiles? files = null)
    {
        files ??= new RealCheckoutFiles();
        if (!files.DirectoryExists(Path.GetFullPath(dir))) return (null, $"checkout not found: {Path.GetFullPath(dir)}");
        var root = BoundCheckout.Canonicalize(Path.GetFullPath(dir), files);
        if (root is null) return (null, "the checkout root could not be resolved");
        var descriptor = Path.Combine(root, SnapshotFileName);
        var gitMarker = Path.Combine(root, ".git");
        if (!files.DirectoryExists(gitMarker) && !files.FileExists(gitMarker) && files.LinkTarget(gitMarker) is null && files.FileExists(descriptor))
        {
            for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent)
            {
                var marker = Path.Combine(parent.FullName, ".git");
                if (files.FileExists(marker) || files.DirectoryExists(marker) || files.LinkTarget(marker) is not null)
                    return (null, "the snapshot is part of a git repository, not a standalone tree");
            }
            if (files.LinkTarget(descriptor) is not null) return (null, "a snapshot descriptor cannot be a link");
            return BindSnapshot(root, descriptor, repoNamed, revisionOf, files);
        }
        return BindGit(root, dir, repoOfOrigin, revisionOf, git ?? new GitProbe(), files);
    }

    // An exported, immutable tree binds without Git: a descriptor beside the files names the repository and
    // revision and the digest of every file. The tree is read only through that list — a file the snapshot
    // does not list is not part of it. The descriptor is the exporter's statement, as `.git` is the cloner's.
    static (BoundCheckout? Checkout, string? Why) BindSnapshot(string root, string descriptor, Func<string, string?> repoNamed, Func<string, (string? Revision, string Why)> revisionOf, ICheckoutFiles files)
    {
        string text;
        try { text = Encoding.UTF8.GetString(files.ReadAllBytes(descriptor) ?? []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"the snapshot descriptor cannot be read: {ex.Message}"); }
        JsonElement doc;
        try { doc = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException ex) { return (null, $"the snapshot descriptor is not valid JSON: {ex.Message}"); }
        if (doc.ValueKind != JsonValueKind.Object) return (null, "the snapshot descriptor is not an object");
        string? Str(string name) => doc.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Str("schemaVersion") != "ua-snapshot.v0") return (null, "the snapshot descriptor is not ua-snapshot.v0");
        var repo = Str("repo"); var commit = Str("commitSha");
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(commit)) return (null, "the snapshot descriptor names no repository or no revision");
        if (!(doc.TryGetProperty("immutable", out var im) && im.ValueKind == JsonValueKind.True)) return (null, "the snapshot descriptor does not state that the tree is immutable");
        var repoKey = repoNamed(repo);
        if (repoKey is null) return (null, $"no repository in the evidence is named '{repo}'");
        var (revision, why) = revisionOf(repoKey);
        if (revision is null) return (null, why);
        if (!string.Equals(revision, commit, StringComparison.OrdinalIgnoreCase)) return (null, $"the snapshot is revision {Short(commit)}; the evidence was taken at {Short(revision)}");
        var listed = new Dictionary<string, string>(Fs.Identity);
        if (doc.TryGetProperty("files", out var fl))
        {
            if (fl.ValueKind != JsonValueKind.Object) return (null, "the snapshot descriptor's file list is not an object");
            foreach (var f in fl.EnumerateObject())
            {
                var relative = f.Name.Replace('\\', '/');
                if (relative.Length == 0 || relative.StartsWith('/') || relative.Split('/').Any(s => s is ".." or "." or "") || relative.Contains(':') || f.Value.ValueKind != JsonValueKind.String) return (null, "the snapshot descriptor lists a path that is not repository-relative");
                if (!listed.TryAdd(relative, f.Value.GetString() ?? "")) return (null, "the snapshot descriptor repeats a path");
            }
        }
        return (new BoundCheckout(root, repoKey, revision!, $"snapshot {SnapshotFileName} (revision {Short(revision)})", true, files, listed), null);
    }

    static (BoundCheckout? Checkout, string? Why) BindGit(string root, string dir, Func<string, string?> repoOfOrigin, Func<string, (string? Revision, string Why)> revisionOf, IGitProbe git, ICheckoutFiles files)
    {
        var (rcHead, head) = git.Run(dir, "rev-parse", "HEAD");
        var headSha = head.Trim();
        if (rcHead != 0 || !Regex.IsMatch(headSha, "^[0-9a-fA-F]{40}$")) return (null, "the checkout is neither a git repository at a commit nor a tree with a verified snapshot descriptor");
        var (rcTop, top) = git.Run(dir, "rev-parse", "--show-toplevel");
        if (rcTop != 0 || !Fs.Identity.Equals(BoundCheckout.Canonicalize(top.Trim(), files), root)) return (null, "the checkout is a part of a git repository, not the repository itself");
        var (rcOrigin, origin) = git.Run(dir, "remote", "get-url", "origin");
        var (repoKey, revision, why) = Identify(rcOrigin == 0 ? origin : "", repoOfOrigin, revisionOf);
        if (repoKey is null) return (null, why);
        if (!string.Equals(headSha, revision!, StringComparison.OrdinalIgnoreCase)) return (null, $"the checkout is at {Short(headSha)}; the evidence was taken at {Short(revision!)}");
        var (rcStatus, status) = git.Run(dir, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
        if (rcStatus != 0) return (null, "the working tree cannot be compared with HEAD");
        var drift = RelevantDrift(status);
        if (drift.Count > 0) return (null, "the working tree differs from HEAD where an edit is decided (" + string.Join(", ", drift.Take(4)) + (drift.Count > 4 ? $" … +{drift.Count - 4} more" : "") + ")");
        // every file handed out is shown to be part of HEAD and equal to it — including a file under an ignored path
        string? PartOfHead(string rel)
        {
            // Git tree paths are exact even on a case-insensitive volume.
            var spec = ":(top,literal)" + rel;
            var (rcTracked, _) = git.Run(dir, "ls-files", "--error-unmatch", "--", spec);
            if (rcTracked != 0) return "is not part of the revision the evidence was taken at";
            var (rcDiff, _) = git.Run(dir, "diff", "--quiet", "HEAD", "--", spec);
            return rcDiff == 0 ? null : "differs from the revision the evidence was taken at";
        }
        return (new BoundCheckout(root, repoKey, revision!, $"git HEAD {Short(revision!)}, origin {origin.Trim()}", true, files, null, PartOfHead), null);
    }

    // A commit of a git repository, read through its object database: the tree `ua push` would commit on top
    // of. Bound like a checkout — the origin names the repository, the commit IS the revision the evidence
    // was taken at — with no working tree in between: what is read is what the commit holds, whatever the
    // checkout's own branch or local changes are. `revision` is a name or sha the caller chose (a base branch).
    internal static (BoundCheckout? Checkout, string? Why) BindCommit(string repoDir, string revision, Func<string, string?> repoOfOrigin, Func<string, (string? Revision, string Why)> revisionOf, IGitProbe? git = null, ICheckoutFiles? files = null)
    {
        git ??= new GitProbe();
        files ??= new RealCheckoutFiles();
        if (!files.DirectoryExists(Path.GetFullPath(repoDir))) return (null, $"checkout not found: {Path.GetFullPath(repoDir)}");
        var root = BoundCheckout.Canonicalize(Path.GetFullPath(repoDir), files);
        if (root is null) return (null, "the checkout root could not be resolved");
        var (rcSha, sha) = git.Run(repoDir, "rev-parse", "--verify", "--end-of-options", revision + "^{commit}");
        var commit = sha.Trim();
        if (rcSha != 0 || !Regex.IsMatch(commit, "^[0-9a-fA-F]{40}$")) return (null, $"'{revision}' is not a commit in the repository");
        var (rcTop, top) = git.Run(repoDir, "rev-parse", "--show-toplevel");
        if (rcTop != 0 || !Fs.Identity.Equals(BoundCheckout.Canonicalize(top.Trim(), files), root)) return (null, "the checkout is a part of a git repository, not the repository itself");
        var (rcOrigin, origin) = git.Run(repoDir, "remote", "get-url", "origin");
        var (repoKey, evidenceRevision, why) = Identify(rcOrigin == 0 ? origin : "", repoOfOrigin, revisionOf);
        if (repoKey is null) return (null, why);
        if (!string.Equals(commit, evidenceRevision!, StringComparison.OrdinalIgnoreCase)) return (null, $"'{revision}' is at {Short(commit)}; the evidence was taken at {Short(evidenceRevision!)}");
        return (new BoundCheckout(root, repoKey, evidenceRevision!, $"git commit {Short(commit)} ('{revision}'), origin {origin.Trim()}", true, new GitTreeFiles(root, repoDir, commit, git)), null);
    }

    // The repository an origin names and the one revision its evidence was taken at — each answered exactly once, or null with the reason.
    static (string? Repo, string? Revision, string? Why) Identify(string origin, Func<string, string?> repoOfOrigin, Func<string, (string? Revision, string Why)> revisionOf)
    {
        if (origin.Trim().Length == 0) return (null, null, "the repository has no origin remote: its identity cannot be checked against the evidence");
        var repoKey = repoOfOrigin(origin);
        if (repoKey is null) return (null, null, $"no repository in the evidence is the one '{origin.Trim()}' names");
        var (revision, why) = revisionOf(repoKey);
        return revision is null ? (null, null, why) : (repoKey, revision, null);
    }

    static string Short(string sha) => sha[..Math.Min(12, sha.Length)];

    // What a local change could alter: any file an edit site is decided from, or any file MSBuild or NuGet picks up on its own.
    internal static bool Relevant(string path)
    {
        var name = path.Split('/')[^1];
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
            || name.Equals("global.json", StringComparison.OrdinalIgnoreCase) || name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase) || name.Equals("packages.config", StringComparison.OrdinalIgnoreCase)
            || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase);
    }

    // `git status --porcelain=v1 -z`: "XY<space>path" entries, a rename followed by the path it had. An
    // ignored file is "!!": listed on its own only when its directory is not ignored as a whole.
    internal static List<string> RelevantDrift(string status)
    {
        var parts = status.Split('\0');
        var drift = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4) continue;
            var renamed = entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C';
            var ignored = entry.StartsWith("!!", StringComparison.Ordinal);
            var path = entry[3..].Replace('\\', '/');
            void Take(string p) { if (Relevant(p) && !(ignored && p.Split('/').Any(s => s is "bin" or "obj"))) drift.Add(p); }
            Take(path);
            if (renamed && i + 1 < parts.Length) Take(parts[++i].Replace('\\', '/'));
        }
        return drift.Order(StringComparer.Ordinal).ToList();
    }

    // (host, path) of an address as git reports an origin: `scheme://[user@]host/owner/name`, `user@host:owner/name`;
    // ("", name) for a local path or a plain name.
    internal static (string Host, string Path) IdentityOfOrigin(string address)
    {
        var (host, path) = ScanEstate.RemoteIdentityOf(address);
        if (host.Length > 0) return (host, path);
        var t = address.Trim().TrimEnd('/');
        if (t.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) t = t[7..];
        var slash = t.Replace('\\', '/').LastIndexOf('/');
        var name = slash >= 0 ? t[(slash + 1)..] : t;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return ("", name);
    }

    // (host, path) of an evidence key: a scan manifest's address without its scheme (`host/owner/name`), or a name.
    internal static (string Host, string Path) IdentityOfEvidence(string key)
    {
        var (host, path) = ScanEstate.RemoteIdentityOf(key);
        if (host.Length > 0) return (host, path);
        var t = key.Trim().TrimEnd('/');
        var slash = t.IndexOf('/');
        return slash >= 0 ? (t[..slash].ToLowerInvariant(), t[(slash + 1)..]) : ("", t);
    }

    // Every file below a directory. A link — file or directory — is not followed and not listed: a tree
    // that holds one is not an immutable snapshot of what it appears to be.
    static IEnumerable<string> FilesBelow(string dir)
    {
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0)
        {
            var at = pending.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(at); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                var full = Path.GetFullPath(entry);
                if (new DirectoryInfo(full).LinkTarget is not null || new FileInfo(full).LinkTarget is not null) continue;
                if (Directory.Exists(full)) pending.Push(full);
                else yield return full;
            }
        }
    }

    // The one evidence repository an origin address names. By host and path when the evidence has both;
    // else by name, and only when one evidence repository carries that name. Never a guess.
    internal static string? RepoForOrigin(string origin, IEnumerable<string> evidenceKeys)
    {
        var (host, path) = IdentityOfOrigin(origin);
        var keys = evidenceKeys.Select(k => (Key: k, Id: IdentityOfEvidence(k))).ToList();
        var full = keys.Where(k => host.Length > 0 && k.Id.Host == host && string.Equals(k.Id.Path, path, StringComparison.Ordinal)).Select(k => k.Key).ToList();
        if (full.Count > 0) return full.Count == 1 ? full[0] : null;
        var leaf = path.Split('/')[^1];
        var byName = keys.Where(k => k.Id.Host.Length == 0 && string.Equals(k.Id.Path, leaf, StringComparison.Ordinal)).Select(k => k.Key).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    // Write the descriptor of an immutable tree: every file below the directory, by digest.
    internal static string WriteSnapshotDescriptor(string dir, string repo, string commitSha)
    {
        dir = Path.GetFullPath(dir);
        var listed = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in FilesBelow(dir))
        {
            var rel = Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');
            if (rel == SnapshotFileName || rel.Split('/').Any(s => s is "bin" or "obj")) continue;
            listed[rel] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        }
        var text = JsonSerializer.Serialize(new { schemaVersion = "ua-snapshot.v0", repo, commitSha, immutable = true, files = listed });
        File.WriteAllText(Path.Combine(dir, SnapshotFileName), text);
        return text;
    }
}
