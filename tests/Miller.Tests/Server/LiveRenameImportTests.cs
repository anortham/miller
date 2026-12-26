using Miller.Core.Editing;
using Miller.Indexing;
using Miller.Server.Hosting;
using Miller.Server.Resolution;
using Miller.Server.Tools;
using Xunit;

namespace Miller.Tests.Server;

[Trait("Category", "Scale")]
public sealed class LiveRenameImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "miller-rename-import-" + Guid.NewGuid().ToString("N"));

    private sealed class NoopLease : IDisposable { public void Dispose() { } }

    private sealed class NoopWriteThrough : IEditWriteThrough
    {
        public void Converge(IReadOnlyList<string> changedFiles) { }
    }

    public LiveRenameImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private EditService.EditResult Rename(string name, string newName, params (string Path, string Content)[] files) =>
        RenameKind("function", name, newName, files);

    private EditService.EditResult RenameKind(
        string kind, string name, string newName, params (string Path, string Content)[] files) =>
        RenameKind(kind, name, newName, "exact", files);

    private EditService.EditResult RenameKind(
        string kind, string name, string newName, string mode, params (string Path, string Content)[] files) =>
        RenameAt(kind, name, newName, mode, targetPath: null, files);

    private EditService.EditResult RenameAt(
        string kind, string name, string newName, string mode, string? targetPath,
        params (string Path, string Content)[] files)
    {
        string binary = ScaleTestSupport.RequireJulieServer();
        foreach ((string path, string content) in files)
        {
            string absolute = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, content);
        }

        string root = PathCanonicalizer.CanonicalizeRoot(_root);
        string db = Path.Combine(root, ".miller", "symbols.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        new JulieExtractRunner(binary).Scan(root, db, force: true);
        var index = MillerRepositoryIndex.Build(SqliteSymbolReader.Read(db));
        var service = new EditService(
            index, new SmartTargetResolver(index), db, root, new EditApplier(() => new NoopLease()), new NoopWriteThrough());
        string target = index.FindByName(name).First(symbol =>
            symbol.Kind == kind && (targetPath is null || symbol.FilePath == targetPath)).SymbolId;
        return service.Execute(new EditRequest("rename_symbol", target) { NewText = newName, Apply = true, RenameMode = mode });
    }

    private string Disk(string path) => File.ReadAllText(Path.Combine(_root, path));

    [Fact]
    public void CommonJsRequire_ShorthandBinding_IsRenamedWithItsUses()
    {
        EditService.EditResult result = Rename("alphaOne", "alphaNew",
            ("lib/b.ts", "export function alphaOne(x: number) { return x; }\n"),
            ("lib/a.ts", "const { alphaOne } = require(\"./b\");\nexport function useA() { return alphaOne(1); }\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(
            "const { alphaNew } = require(\"./b\");\nexport function useA() { return alphaNew(1); }\n",
            Disk("lib/a.ts"));
    }

    [Fact]
    public void CommonJsRequire_AliasedBinding_RenamesOnlyTheImportedName()
    {
        EditService.EditResult result = Rename("betaTwo", "betaNew",
            ("lib/b.ts", "export function betaTwo(x: number) { return x; }\n"),
            ("lib/a.ts", "const { betaTwo: gammaX } = require(\"./b\");\nexport const a = 1;\n"));

        Assert.True(result.Applied, result.Output);
        Assert.StartsWith("const { betaNew: gammaX } = require(\"./b\");", Disk("lib/a.ts"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ts")]
    [InlineData("js")]
    public void EsImport_MultiLineStatement_IsRenamedWithItsUses(string extension)
    {
        EditService.EditResult result = Rename("alphaOne", "alphaNew",
            ($"lib/b.{extension}", "export function alphaOne(x) { return x; }\nexport function betaTwo(x) { return x; }\n"),
            ($"lib/c.{extension}", "import {\n  alphaOne,\n  betaTwo as delta,\n} from \"./b\";\nexport const z = alphaOne(3);\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(
            "import {\n  alphaNew,\n  betaTwo as delta,\n} from \"./b\";\nexport const z = alphaNew(3);\n",
            Disk($"lib/c.{extension}"));
    }

    [Fact]
    public void PythonRelativeImport_IsRenamedWithItsUses()
    {
        EditService.EditResult result = Rename("alpha_one", "alpha_new",
            ("lib/__init__.py", ""),
            ("lib/m.py", "def alpha_one(x):\n    return x\n"),
            ("lib/n.py", "from .m import alpha_one\nprint(alpha_one(1))\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal("from .m import alpha_new\nprint(alpha_new(1))\n", Disk("lib/n.py"));
    }

    [Fact]
    public void ImportThroughAnotherModule_WithoutUses_RefusesExactModeAndNamesTheImport()
    {
        EditService.EditResult result = Rename("alphaOne", "alphaNew",
            ("lib/b.ts", "export function alphaOne(x: number) { return x; }\n"),
            ("lib/index.ts", "export * from \"./b\";\n"),
            ("app.ts", "import { alphaOne as local } from \"./lib\";\nexport const z = 1;\n"));

        Assert.False(result.Applied);
        Assert.Contains("incomplete exact reference coverage", result.Output, StringComparison.Ordinal);
        Assert.Contains("app.ts:1", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportOfAnotherModulesHomonym_IsLeftAlone()
    {
        EditService.EditResult result = Rename("alphaOne", "alphaNew",
            ("lib/b.ts", "export function alphaOne(x: number) { return x; }\n"),
            ("lib/other.ts", "export function alphaOne(x: number) { return x; }\n"),
            ("lib/c.ts", "import { alphaOne } from \"./other\";\nexport const z = 1;\n"));

        Assert.True(result.Applied, result.Output);
        Assert.StartsWith("import { alphaOne } from", Disk("lib/c.ts"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("kotlin", "function", "alpha",
        "p/a/A.kt", "package p.a\nfun alpha() = 1\n",
        "u/U.kt", "package u\nimport p.a.alpha\nfun one() = alpha()\n",
        "import p.a.NEW\nfun one() = NEW()")]
    [InlineData("php", "class", "User",
        "app/Models/User.php", "<?php\nnamespace App\\Models;\nclass User { }\n",
        "app/Use.php", "<?php\nnamespace App\\X;\nuse App\\Models\\User;\nfunction f() { return new User(); }\n",
        "use App\\Models\\NEW;\nfunction f() { return new NEW(); }")]
    [InlineData("java", "class", "Bar",
        "com/foo/Bar.java", "package com.foo;\npublic class Bar { }\n",
        "com/x/Use.java", "package com.x;\nimport com.foo.Bar;\nclass Use { Bar b; }\n",
        "import com.foo.NEW;\nclass Use { NEW b; }")]
    [InlineData("python", "function", "alpha",
        "pkg/m.py", "def alpha(x):\n    return x\n",
        "n.py", "from pkg.m import alpha as al\nprint(al(1))\n",
        "from pkg.m import NEW as al\nprint(al(1))")]
    [InlineData("python", "function", "config",
        "lib/config.py", "def config(x):\n    return x\n",
        "lib/n.py", "from .config import config\nprint(config(1))\n",
        "from .config import NEW\nprint(NEW(1))")]
    [InlineData("rust", "function", "alpha",
        "src/a.rs", "pub fn alpha() {}\n",
        "src/main.rs", "mod a;\nuse crate::a::{alpha as al};\nfn main() { al(); }\n",
        "use crate::a::{NEW as al};\nfn main() { al(); }")]
    public void QualifiedImport_IsRenamed(
        string language, string kind, string name,
        string definitionPath, string definition, string importingPath, string importing, string expected)
    {
        EditService.EditResult result = RenameKind(
            kind, name, "NEW", (definitionPath, definition), (importingPath, importing));

        Assert.True(result.Applied, $"{language}: {result.Output}");
        Assert.Contains(expected, Disk(importingPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("java", "method", "max",
        "com/foo/Bar.java", "package com.foo;\npublic class Bar { static int max(int a) { return a; } }\n",
        "com/foo/Use.java", "package com.foo;\nimport static java.lang.Math.max;\nclass Use { int m() { return Bar.max(1); } }\n")]
    [InlineData("python", "method", "shut",
        "store.py", "class Store:\n    def shut(self):\n        return 1\n",
        "use.py", "from other import shut\nfrom store import Store\ndef f(s: Store):\n    return s.shut()\n")]
    [InlineData("typescript", "method", "open",
        "store.ts", "export class Store { open(x: number) { return x; } }\nexport function open(x: number) { return x; }\n",
        "use.ts", "import { open as o } from \"./store\";\nexport const z = o(1);\n")]
    public void ImportOfAnotherSymbol_IsLeftAlone(
        string language, string kind, string name,
        string definitionPath, string definition, string importingPath, string importing)
    {
        string importLine = importing.Split('\n').First(line => line.Contains(name, StringComparison.Ordinal));

        EditService.EditResult result = RenameKind(
            kind, name, "Renamed", (definitionPath, definition), (importingPath, importing));

        Assert.True(result.Applied, $"{language}: {result.Output}");
        Assert.Contains(importLine, Disk(importingPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("method", "public class Host { public int Json() { return 1; } }", "h.Json()", "h.Renamed()")]
    [InlineData("class", "public class Json { } public class Host { }", "1", "return 1")]
    public void CSharpNamespaceImport_WithTheOldName_IsLeftAlone(string kind, string definition, string use, string renamedUse)
    {
        EditService.EditResult result = RenameKind(kind, "Json", "Renamed",
            ("Host.cs", $"namespace App;\n{definition}\n"),
            ("Use.cs", $"using System.Text.Json;\nnamespace App;\npublic class Use {{ public object M(Host h) {{ return {use}; }} }}\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Contains("using System.Text.Json;", Disk("Use.cs"), StringComparison.Ordinal);
        Assert.Contains(renamedUse, Disk("Use.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void CSharpTypeNamedLikeItsNamespace_KeepsTheNamespaceAndItsUsings()
    {
        EditService.EditResult result = RenameKind("class", "Order", "Purchase",
            ("Order.cs", "namespace App.Order;\n\npublic class Order { }\n"),
            ("V.cs", "using App.Order;\nnamespace Z;\npublic class V { Order y; }\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal("namespace App.Order;\n\npublic class Purchase { }\n", Disk("Order.cs"));
        Assert.Equal("using App.Order;\nnamespace Z;\npublic class V { Purchase y; }\n", Disk("V.cs"));
    }

    [Theory]
    [InlineData("class", "Order",
        "src/Entity/Order.php", "<?php\nnamespace App\\Entity;\nclass Order {}\n",
        "src/Entity/Order/Line.php", "<?php\nnamespace App\\Entity\\Order;\nclass Line {}\n",
        "src/S.php", "<?php\nnamespace App;\nuse App\\Entity\\Order\\Line;\nclass S { function f(Line $l) {} }\n")]
    [InlineData("class", "Exception",
        "src/Exception.php", "<?php\nnamespace App;\nclass Exception extends \\RuntimeException {}\n",
        "src/B.php", "<?php\nnamespace App;\nclass B {}\n",
        "src/A.php", "<?php\nnamespace App\\Http;\nuse Exception;\nclass A { function f() { return 1; } }\n")]
    [InlineData("function", "theme",
        "ui/App.kt", "package com.x.ui\n\nfun theme(): Int = 1\nval q = theme()\n",
        "ui/theme/Color.kt", "package com.x.ui.theme\n\nval Red = 1\n",
        "app/Main.kt", "package com.x.app\n\nimport com.x.ui.theme.Red\n\nfun main() { println(Red) }\n")]
    [InlineData("struct", "client",
        "svc/svc.go", "package svc\n\ntype client struct{}\n\nfunc New() *client { return &client{} }\n",
        "c/c.go", "package c\n",
        "b/b.go", "package b\n\nimport client \"github.com/x/client\"\n\nfunc F(c *client.Client) {}\n")]
    [InlineData("enum", "MyLib",
        "Sources/MyLib/MyLib.swift", "public enum MyLib {\n    public static let v = 1\n}\n",
        "Sources/MyLib/B.swift", "public let b = 1\n",
        "Tests/MyLibTests/T.swift", "import XCTest\n@testable import MyLib\n\nfinal class T: XCTestCase {\n}\n")]
    public void ImportOfAModuleWithTheOldName_IsLeftAlone(
        string kind, string name, string definitionPath, string definition,
        string otherPath, string other, string importingPath, string importing)
    {
        EditService.EditResult result = RenameKind(kind, name, "Renamed",
            (definitionPath, definition), (otherPath, other), (importingPath, importing));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(importing, Disk(importingPath));
    }

    [Fact]
    public void FSharpOpen_OfTheCompanionModule_IsLeftAlone()
    {
        string use = "module App.Use\n\nopen Domain\nopen Domain.Order\n\nlet f () = 1\n";
        EditService.EditResult result = RenameKind("struct", "Order", "Purchase",
            ("Domain.fs", "namespace Domain\n\ntype Order = { Id: int }\n\nmodule Order =\n    let one = 1\n"),
            ("Use.fs", use));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(use, Disk("Use.fs"));
    }

    [Fact]
    public void RustStandardLibraryImport_WithTheOldName_IsLeftAlone()
    {
        EditService.EditResult result = RenameKind("struct", "Display", "Disp",
            ("src/a.rs", "pub struct Display;\n"),
            ("src/c.rs", "use std::fmt::Display;\npub fn m() {}\n"));

        Assert.True(result.Applied, result.Output);
        Assert.StartsWith("use std::fmt::Display;", Disk("src/c.rs"), StringComparison.Ordinal);
    }

    [Fact]
    public void PythonStandardLibraryImport_InTheFileWithTheSameModuleName_IsLeftAlone()
    {
        EditService.EditResult result = RenameKind("class", "RotatingFileHandler", "AppFileHandler",
            ("app/logging/handlers.py",
                "from logging.handlers import RotatingFileHandler as _Base\n\nclass RotatingFileHandler(_Base):\n    pass\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(
            "from logging.handlers import RotatingFileHandler as _Base\n\nclass AppFileHandler(_Base):\n    pass\n",
            Disk("app/logging/handlers.py"));
    }

    [Fact]
    public void PythonImport_ThatMatchesOnlyTheEndOfTheModulePath_IsNeverAnExactSite()
    {
        EditService.EditResult result = RenameKind("class", "RotatingFileHandler", "AppFileHandler",
            ("app/auditing/handlers.py", "class RotatingFileHandler:\n    pass\n"),
            ("app/other.py", "from auditing.handlers import RotatingFileHandler as Std\n"));

        Assert.False(result.Applied);
        Assert.Contains("app/other.py:1", result.Output.Split("candidate sites")[1], StringComparison.Ordinal);
        Assert.DoesNotContain("app/other.py:1", result.Output.Split("candidate sites")[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("function", "format", "src/format.ts", "src/format.ts",
        "import { format as baseFormat } from \"./base\";\nexport function format(x: number) { return baseFormat(x) + 1; }\nexport const d = format(2);\n",
        "src/base/index.ts", "export * from \"./format\";\n",
        "src/base/format.ts", "export function format(x: number) { return x; }\n")]
    [InlineData("function", "format", "src/format.ts", "src/format.ts",
        "import { format as baseFormat } from \"@/base/format\";\nexport function format(x: number) { return baseFormat(x) + 1; }\n",
        "src/base/index.ts", "",
        "src/base/format.ts", "export function format(x: number) { return x; }\n")]
    [InlineData("function", "format", "src/format.ts", "src/c.ts",
        "import { format as dateFormat } from \"./date.service\";\nexport const q = dateFormat(2);\n",
        "src/date.service.ts", "export function format(x: number) { return x; }\n",
        "src/format.ts", "export function format(x: number) { return x; }\n")]
    [InlineData("function", "format", "src/format.ts", "src/c.ts",
        "import { format as dateFormat } from \"./date.js\";\nexport const q = dateFormat(2);\n",
        "src/date.ts", "export function format(x: number) { return x; }\n",
        "src/format.ts", "export function format(x: number) { return x; }\n")]
    [InlineData("function", "load", "app/load.py", "app/load.py",
        "from .base import load as _load\n\ndef load(x):\n    return _load(x)\n\ndef go():\n    return load(1)\n",
        "app/base/__init__.py", "from .io import load\n",
        "app/base/io.py", "def load(x):\n    return x\n")]
    [InlineData("function", "getLogger", "src/logging.py", "src/main.py",
        "from logging import getLogger as std_logger\nfrom src.logging import getLogger\nlog = getLogger(\"a\")\nraw = std_logger(\"b\")\n",
        "src/__init__.py", "",
        "src/logging.py", "def getLogger(name):\n    return name\n")]
    [InlineData("function", "load", "app/json.py", "app/z.py",
        "from json import load as jl\nz = jl(1)\n",
        "app/__init__.py", "",
        "app/json.py", "def load(x):\n    return x\nQ = load(1)\n")]
    [InlineData("function", "format", "src/format.ts", "src/c.ts",
        "import { format as apiFormat } from \"./gen/api\";\nexport const q = apiFormat(2);\n",
        "src/d.ts", "export const d = 1;\n",
        "src/format.ts", "export function format(x: number) { return x; }\n")]
    public void AliasedImportOfAHomonym_IsLeftAlone(
        string kind, string name, string targetPath, string importingPath, string importing,
        string secondPath, string second, string thirdPath, string third)
    {
        EditService.EditResult result = RenameAt(kind, name, "Renamed", "exact", targetPath,
            (importingPath, importing), (secondPath, second), (thirdPath, third));

        Assert.True(result.Applied, result.Output);
        Assert.StartsWith(importing.Split('\n')[0], Disk(importingPath), StringComparison.Ordinal);
    }

    [Fact]
    public void ImportThroughABarrel_IsRenamedWithItsUsesInFallbackMode()
    {
        EditService.EditResult result = RenameKind("function", "alpha", "beta", "include_fallback",
            ("src/lib/b.ts", "export function alpha(x: number) { return x; }\n"),
            ("src/lib/index.ts", "export * from \"./b\";\n"),
            ("src/app.ts", "import { alpha } from \"./lib\";\nexport const z = alpha(1);\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal("import { beta } from \"./lib\";\nexport const z = beta(1);\n", Disk("src/app.ts"));
    }

    [Fact]
    public void RustGroupImport_OfTheTypeAndItsVariants_IsRenamed()
    {
        EditService.EditResult result = RenameKind("enum", "Shape", "Form",
            ("src/a.rs", "pub enum Shape { Round }\n"),
            ("src/c.rs", "use crate::a::Shape::{self, Round};\npub fn m(s: Shape) { let _ = Round; }\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(
            "use crate::a::Form::{self, Round};\npub fn m(s: Form) { let _ = Round; }\n", Disk("src/c.rs"));
    }

    [Theory]
    [InlineData("b.ts", "export function alpha(x: number) { return x; }\n",
        "a.ts", "import {\n  // alpha is great\n  alpha, /* alpha */\n} from \"./b\";\nexport const z = alpha(1);\n",
        "import {\n  // alpha is great\n  NEW, /* alpha */\n} from \"./b\";\nexport const z = NEW(1);\n")]
    [InlineData("pkg/m.py", "def alpha(x):\n    return x\n\ndef gamma(x):\n    return x\n",
        "n.py", "from pkg.m import (\n    gamma,\n    alpha,  # alpha here\n)\nprint(alpha(1))\n",
        "from pkg.m import (\n    gamma,\n    NEW,  # alpha here\n)\nprint(NEW(1))\n")]
    public void ImportWithACommentThatNamesTheSymbol_IsRenamed(
        string definitionPath, string definition, string importingPath, string importing, string expected)
    {
        EditService.EditResult result = Rename("alpha", "NEW", (definitionPath, definition), (importingPath, importing));

        Assert.True(result.Applied, result.Output);
        Assert.Equal(expected, Disk(importingPath));
    }

    [Theory]
    [InlineData("@/lib", "{}")]
    [InlineData("@org/lib", "{\"dependencies\":{\"@org/lib\":\"workspace:*\"}}")]
    public void ImportThroughAnAliasedBarrel_IsACandidate(string source, string manifest)
    {
        EditService.EditResult result = Rename("alpha", "beta",
            ("package.json", manifest),
            ("src/lib/b.ts", "export function alpha(x: number) { return x; }\n"),
            ("src/lib/index.ts", "export * from \"./b\";\n"),
            ("src/app.ts", $"import {{ alpha as al }} from \"{source}\";\nexport const z = al(1);\n"));

        Assert.False(result.Applied);
        Assert.Contains("src/app.ts:1", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("date-fns/format", "{\"dependencies\":{\"date-fns\":\"^3.0.0\"}}")]
    [InlineData("date-fns/format", "{}")]
    [InlineData("node:util", "{}")]
    [InlineData("util", "{}")]
    public void ImportOfAnInstalledPackage_IsLeftAlone(string source, string manifest)
    {
        string import = $"import {{ format }} from \"{source}\";";
        EditService.EditResult result = Rename("format", "fmt",
            ("package.json", manifest),
            ("src/format.ts", "export function format(x: number) { return x; }\nformat(2);\n"),
            ("src/a.ts", import + "\nexport const z = 1;\n"));

        Assert.True(result.Applied, result.Output);
        Assert.StartsWith(import, Disk("src/a.ts"), StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultImportFromTheDefiningFile_RenamesTheBindingWithItsUsesInFallbackMode()
    {
        EditService.EditResult result = RenameKind("function", "alpha", "beta", "include_fallback",
            ("b.ts", "export default function alpha(x: number) { return x; }\n"),
            ("app.ts", "import alpha from \"./b\";\nexport const z = alpha(1);\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Equal("import beta from \"./b\";\nexport const z = beta(1);\n", Disk("app.ts"));
    }

    [Theory]
    [InlineData("com/foo/B.java",
        "package com.foo;\npublic class B { public static int max(int a) { return a; } public static class Inner { } }\n",
        "com/x/Use.java",
        "package com.x;\nimport static com.foo.B.max;\nimport com.foo.B.Inner;\nimport static com.foo.B.*;\nclass Use { int m() { return max(1); } }\n",
        "import static com.foo.C.max;\nimport com.foo.C.Inner;\nimport static com.foo.C.*;")]
    [InlineData("p/B.kt", "package p\nclass B { companion object { val X = 1 } }\n",
        "u/U.kt", "package u\nimport p.B.Companion.X\nval y = X\n",
        "import p.C.Companion.X")]
    public void ImportOfSomethingInsideTheRenamedType_FollowsTheType(
        string definitionPath, string definition, string importingPath, string importing, string expected)
    {
        EditService.EditResult result = RenameKind(
            "class", "B", "C", (definitionPath, definition), (importingPath, importing));

        Assert.True(result.Applied, result.Output);
        Assert.Contains(expected, Disk(importingPath), StringComparison.Ordinal);
    }

    [Fact]
    public void WildcardImport_PackageSegmentWithTheOldName_IsLeftAlone()
    {
        EditService.EditResult result = RenameKind("method", "foo", "renamed",
            ("com/foo/Bar.java", "package com.foo;\npublic class Bar { int foo() { return 1; } }\n"),
            ("com/x/Use.java", "package com.x;\nimport com.foo.*;\nclass Use { int m(Bar b) { return b.foo(); } }\n"));

        Assert.True(result.Applied, result.Output);
        Assert.Contains("import com.foo.*;", Disk("com/x/Use.java"), StringComparison.Ordinal);
    }
}
