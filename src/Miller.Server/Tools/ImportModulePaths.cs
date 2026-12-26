using System.Text.Json;
using Miller.Core.Resolution;

namespace Miller.Server.Tools;

/// <summary>Maps the module part of an import statement to workspace files and name segments.</summary>
internal static class ImportModulePaths
{
    private static readonly char[] Separators = ['.', '\\', ':'];

    /// <summary>The workspace file a file-relative import names, or null when no indexed path proves it.</summary>
    internal static string? Resolve(string importingPath, string source, string language, Func<string, string> toAbsolute) =>
        Candidates(importingPath, source, language).FirstOrDefault(path => File.Exists(toAbsolute(path)));

    /// <summary>Languages whose import names a file or a package, never a dotted module of this workspace.</summary>
    internal static bool UsesFileSpecifiers(string language) =>
        language is not ("python" or "java" or "kotlin" or "scala" or "csharp" or "vbnet" or "fsharp" or "php" or "rust" or "swift");

    private static readonly string[] ScriptLanguages = ["javascript", "typescript", "tsx", "jsx", "vue", "svelte"];

    private static readonly string[] ScriptExtensions =
        [".ts", ".tsx", ".mts", ".cts", ".d.ts", ".js", ".jsx", ".mjs", ".cjs"];

    private static readonly string[] NodeModules =
    [
        "assert", "async_hooks", "buffer", "child_process", "cluster", "console", "constants", "crypto", "dgram",
        "diagnostics_channel", "dns", "domain", "events", "fs", "http", "http2", "https", "inspector", "module", "net",
        "os", "path", "perf_hooks", "process", "punycode", "querystring", "readline", "repl", "stream",
        "string_decoder", "timers", "tls", "tty", "url", "util", "v8", "vm", "wasi", "worker_threads", "zlib",
    ];

    private static readonly HashSet<string> PythonStandardModules = new(StringComparer.Ordinal)
    {
        "abc", "annotationlib", "antigravity", "argparse", "array", "ast", "asyncio", "atexit", "base64", "bdb",
        "binascii", "bisect", "builtins", "bz2", "cProfile", "calendar", "cmath", "cmd", "code", "codecs", "codeop",
        "collections", "colorsys", "compileall", "compression", "concurrent", "configparser", "contextlib",
        "contextvars", "copy", "copyreg", "csv", "ctypes", "curses", "dataclasses", "datetime", "dbm", "decimal",
        "difflib", "dis", "doctest", "email", "encodings", "ensurepip", "enum", "errno", "faulthandler", "fcntl",
        "filecmp", "fileinput", "fnmatch", "fractions", "ftplib", "functools", "gc", "genericpath", "getopt",
        "getpass", "gettext", "glob", "graphlib", "grp", "gzip", "hashlib", "heapq", "hmac", "html", "http",
        "idlelib", "imaplib", "importlib", "inspect", "io", "ipaddress", "itertools", "json", "keyword",
        "linecache", "locale", "logging", "lzma", "mailbox", "marshal", "math", "mimetypes", "mmap", "modulefinder",
        "msvcrt", "multiprocessing", "netrc", "nt", "ntpath", "nturl2path", "numbers", "opcode", "operator",
        "optparse", "os", "pathlib", "pdb", "pickle", "pickletools", "pkgutil", "platform", "plistlib", "poplib",
        "posix", "posixpath", "pprint", "profile", "profiling", "pstats", "pty", "pwd", "py_compile", "pyclbr",
        "pydoc", "pydoc_data", "pyexpat", "queue", "quopri", "random", "re", "readline", "reprlib", "resource",
        "rlcompleter", "runpy", "sched", "secrets", "select", "selectors", "shelve", "shlex", "shutil", "signal",
        "site", "smtplib", "socket", "socketserver", "sqlite3", "ssl", "stat", "statistics", "string", "stringprep",
        "struct", "subprocess", "symtable", "sys", "sysconfig", "syslog", "tabnanny", "tarfile", "tempfile",
        "termios", "textwrap", "this", "threading", "time", "timeit", "tkinter", "token", "tokenize", "tomllib",
        "trace", "traceback", "tracemalloc", "tty", "turtle", "turtledemo", "types", "typing", "unicodedata",
        "unittest", "urllib", "uuid", "venv", "warnings", "wave", "weakref", "webbrowser", "winreg", "winsound",
        "wsgiref", "xml", "xmlrpc", "zipapp", "zipfile", "zipimport", "zlib", "zoneinfo",
    };

    private static readonly string[] DependencyLists =
        ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies"];

    internal static bool IsPythonStandardModule(string name) => PythonStandardModules.Contains(name);

    /// <summary>
    /// How many trailing segments of a specifier match consecutive segments of a file path. An alias or a package
    /// scope replaces an unknown prefix, so only the end of the specifier can be compared.
    /// </summary>
    internal static int SharedPathLength(string source, string filePath)
    {
        string[] segments = Segments(source, '/');
        if (segments.Length == 0)
            return 0;
        segments[^1] = Path.GetFileNameWithoutExtension(segments[^1]);
        string path = "/" + filePath[..^Path.GetExtension(filePath).Length] + "/";
        for (int length = segments.Length; length > 0; length--)
        {
            string tail = string.Join('/', segments[^length..]).TrimStart('@', '~', '#');
            if (tail.Length > 0 && path.Contains("/" + tail + "/", StringComparison.Ordinal))
                return length;
        }

        return 0;
    }

    /// <summary>
    /// Whether a specifier that is not relative can name <paramref name="targetPath"/>: through a path alias, a base
    /// directory, or a package that is itself part of the workspace. A package from a registry never can.
    /// </summary>
    internal static bool MayReachThroughAlias(
        string importingPath, string source, string language, string targetPath, Func<string, string> toAbsolute)
    {
        string[] segments = Segments(source, '/');
        if (segments.Length == 0)
            return false;
        string stem = Path.GetFileNameWithoutExtension(targetPath);
        if (!ScriptLanguages.Contains(language))
            return segments[^1] == stem;
        if (source.Contains(':') || NodeModules.Contains(segments[0]))
            return false;
        if (segments[0] is "@" or "~" || source[0] == '#')
            return true;

        string package = source[0] == '@' && segments.Length > 1 ? segments[0] + "/" + segments[1] : segments[0];
        if (IsWorkspacePackage(importingPath, package, toAbsolute) is { } isWorkspacePackage)
            return isWorkspacePackage;
        string withoutExtension = targetPath[..^Path.GetExtension(targetPath).Length];
        return ("/" + withoutExtension + "/").Contains("/" + segments[^1].TrimStart('@') + "/", StringComparison.Ordinal)
            && (segments.Length == 1 || source[0] == '@'
                || ("/" + withoutExtension + "/").Contains("/" + source + "/", StringComparison.Ordinal));
    }

    private static bool? IsWorkspacePackage(string importingPath, string package, Func<string, string> toAbsolute)
    {
        for (string directory = Directory(importingPath); ; directory = Directory(directory))
        {
            string prefix = directory.Length == 0 ? string.Empty : directory + "/";
            if (DeclaredVersion(toAbsolute(prefix + "package.json"), package) is { } version)
            {
                return version is "*" || version.StartsWith("workspace:", StringComparison.Ordinal)
                    || version.StartsWith("file:", StringComparison.Ordinal)
                    || version.StartsWith("link:", StringComparison.Ordinal)
                    || version.StartsWith("portal:", StringComparison.Ordinal)
                    || IsLinkedIntoWorkspace(toAbsolute(prefix + "node_modules/" + package));
            }

            if (directory.Length == 0)
                return null;
        }
    }

    private static string? DeclaredVersion(string manifestPath, string package)
    {
        if (!File.Exists(manifestPath))
            return null;
        try
        {
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            foreach (string list in DependencyLists)
            {
                if (manifest.RootElement.ValueKind == JsonValueKind.Object
                    && manifest.RootElement.TryGetProperty(list, out JsonElement packages)
                    && packages.ValueKind == JsonValueKind.Object
                    && packages.TryGetProperty(package, out JsonElement version))
                {
                    return version.ToString();
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static bool IsLinkedIntoWorkspace(string installedPath)
    {
        try
        {
            return System.IO.Directory.ResolveLinkTarget(installedPath, returnFinalTarget: true) is { } linked
                && !linked.FullName.Replace('\\', '/').Contains("/node_modules/", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string Directory(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    /// <summary>The name segments of a qualified path, without the parts that only mean "this package".</summary>
    internal static string[] Segments(string qualifiedPath) =>
        [.. Segments(qualifiedPath, Separators).SkipWhile(static segment => IsPackageRelative(segment))];

    /// <summary>Whether a Rust path starts at this crate or module, so its first segment is not another crate.</summary>
    internal static bool StartsInPackage(string qualifiedPath) =>
        Segments(qualifiedPath, Separators) is [var first, ..] && IsPackageRelative(first);

    /// <summary>Whether a Rust path starts at a crate of the standard library.</summary>
    internal static bool StartsInStandardLibrary(string qualifiedPath) =>
        Segments(qualifiedPath, Separators) is ["std" or "core" or "alloc", ..];

    private static bool IsPackageRelative(string segment) => segment is "crate" or "self" or "super";

    internal static string[] Segments(string path, params char[] separators) =>
        path.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> Candidates(string importingPath, string source, string language)
    {
        if (language == "python")
            return PythonCandidates(importingPath, source);
        if (source.StartsWith("./", StringComparison.Ordinal) || source.StartsWith("../", StringComparison.Ordinal))
        {
            string dialect = language == "javascript" ? language : "typescript";
            return ImportBinding.ModuleCandidates(importingPath, source, dialect)
                .Concat(DottedNameCandidates(importingPath, source));
        }

        return Path.HasExtension(source) && !source.Contains(':') && UsesFileSpecifiers(language)
            ? ImportBinding.ModuleCandidates(importingPath, "./" + source, language)
            : [];
    }

    /// <summary>
    /// The files behind <c>./date.service</c>, where the dot is part of the name, and behind <c>./date.js</c>, which
    /// TypeScript maps back to its own source file.
    /// </summary>
    private static IEnumerable<string> DottedNameCandidates(string importingPath, string source)
    {
        string? written = Path.GetFileName(source).Contains('.')
            ? ImportBinding.ModuleCandidates(importingPath, source, "typescript").FirstOrDefault()
            : null;
        if (written is null)
            yield break;
        foreach (string extension in ScriptExtensions)
            yield return written + extension;
        if (Path.GetExtension(written) is ".js" or ".jsx" or ".mjs" or ".cjs")
        {
            string withoutExtension = written[..^Path.GetExtension(written).Length];
            foreach (string extension in ScriptExtensions)
                yield return withoutExtension + extension;
        }
    }

    private static IEnumerable<string> PythonCandidates(string importingPath, string source)
    {
        int level = source.TakeWhile(static character => character == '.').Count();
        if (level == 0)
            yield break;
        string[] directory = Segments(Directory(importingPath), '/');
        if (level - 1 > directory.Length)
            yield break;

        string module = string.Join('/', (string[])[.. directory[..^(level - 1)], .. Segments(source, '.')]);
        yield return module + ".py";
        yield return module.Length == 0 ? "__init__.py" : module + "/__init__.py";
    }
}
