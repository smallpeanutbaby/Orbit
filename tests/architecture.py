"""静态检查 .slnx、项目引用和直接依赖，运行 python3 tests/architecture.py。"""

import re
from pathlib import Path
import unittest
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[1]
DOMAIN, APP, INFRA, HOST = "Orbit.Domain", "Orbit.Application", "Orbit.Infrastructure", "Orbit"
ALLOWED = {
    DOMAIN: set(),
    APP: {DOMAIN},
    INFRA: {DOMAIN, APP},
    HOST: {DOMAIN, APP, INFRA},
    "Orbit.Client": set(),
    "Orbit.Extensions": {"Orbit.Client"},
    "Orbit.Yarp": {"Orbit.Client"},
    "Orbit.Ocelot": {"Orbit.Client"},
}
PROJECTS = {name: ROOT / "src" / name / (name + ".csproj") for name in ALLOWED}
CORE_EXCLUDES = (
    "Microsoft.NET.Sdk.Web", "Microsoft.AspNetCore", "System.Data",
    "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "Microsoft.Data.SqlClient",
    "Npgsql", "MySqlConnector", "MySql", "Oracle.ManagedDataAccess", "SQLitePCLRaw",
)


def references(file, element, attribute):
    # 统一处理 Windows 和 Unix 的相对路径分隔符。
    for item in ElementTree.parse(file).iter(element):
        if attribute in item.attrib:
            yield (file.parent / item.attrib[attribute].replace("\\", "/")).resolve()


def dependencies(project):
    """检查直接声明。宿主通过基础设施层间接获得驱动是允许的。"""
    root = ElementTree.parse(project).getroot()
    yield project, root.get("Sdk", "")
    for tag in ("PackageReference", "FrameworkReference", "Reference"):
        for item in root.iter(tag):
            yield project, item.get("Include", "").split(",")[0]
    imports = re.compile(
        r"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:\w+\s*=\s*)?(?:global::)?([\w.]+)\s*;",
        re.MULTILINE)
    for source in project.parent.rglob("*.cs"):
        if {"bin", "obj"}.intersection(source.relative_to(project.parent).parts):
            continue
        for namespace in imports.findall(source.read_text(encoding="utf-8-sig")):
            yield source, namespace


class Architecture(unittest.TestCase):
    """文件布局是仓库约定。类型声明必须顶格书写，嵌套的私有类型不单独计算。"""

    def test_source_layout(self):
        # 限定手写源码，跳过 SDK 自动生成代码。命名空间按项目名与相对目录拼接。
        declaration = re.compile(
            r"^(?:(?:public|internal|sealed|abstract|static|readonly|ref|partial|file)\s+)*"
            r"(?:record(?: struct| class)?|class|struct|enum|interface)\s+(\w+)", re.MULTILINE)
        for file in references(ROOT / "Orbit.slnx", "Project", "Path"):
            folder = file.parent
            for path in folder.rglob("*.cs"):
                relative = path.relative_to(folder)
                if {"bin", "obj"}.intersection(relative.parts):
                    continue
                code = path.read_text(encoding="utf-8-sig")
                with self.subTest(path=path.relative_to(ROOT)):
                    types = declaration.findall(code)
                    if path.name in {"Program.cs", "GlobalUsings.cs"}:
                        self.assertFalse(types, "入口和全局引用文件不得混入业务类型")
                        continue
                    self.assertEqual(types, [path.stem], "一个文件只声明一个同名顶层类型")
                    expected = ".".join((file.stem, *relative.parent.parts))
                    self.assertRegex(code, rf"(?m)^namespace {re.escape(expected)};$")
                    self.assertIn("/// <summary>", code, "请写明类型的业务职责")

    def test_domain_modules(self):
        # 新增业务目录可以扩展此清单。领域层不能在根目录重新堆放杂项类型。
        domain = PROJECTS[DOMAIN].parent
        self.assertEqual(list(domain.glob("*.cs")), [])
        for module in ("Naming", "Configuration", "Clusters", "Namespaces", "Auditing", "Common"):
            self.assertTrue(any((domain / module).glob("*.cs")), module)

    def test_solution(self):
        paths = set(references(ROOT / "Orbit.slnx", "Project", "Path"))
        # 把示例和测试一起纳入构建，避免新增项目未加入解决方案而逃过验证。
        actual = {p.resolve() for root in ("src", "tests", "examples")
                  for p in (ROOT / root).rglob("*.csproj")
                  if not {"bin", "obj"}.intersection(p.relative_to(ROOT).parts)}
        self.assertSetEqual(paths, actual)
        for project in PROJECTS.values():
            with self.subTest(project=project.stem):
                self.assertTrue(project.is_file(), f"缺少 {project.relative_to(ROOT)}")
                self.assertIn(project, paths)

    def test_project_reference_direction(self):
        # 限制跨层引用，同时检查各层必须依赖的上游项目。
        for name, project in PROJECTS.items():
            with self.subTest(project=name):
                actual = set(references(project, "ProjectReference", "Include"))
                allowed = {PROJECTS[other] for other in ALLOWED[name]}
                self.assertFalse(actual - allowed, f"不允许的项目引用 {actual - allowed}")
                if name in ("Orbit.Extensions", "Orbit.Yarp", "Orbit.Ocelot"):
                    self.assertEqual(actual, {PROJECTS["Orbit.Client"]})
                elif name == APP:
                    self.assertIn(PROJECTS[DOMAIN], actual)
                elif name == INFRA:
                    self.assertIn(PROJECTS[APP], actual)
                elif name == HOST:
                    self.assertIn(PROJECTS[INFRA], actual)

    def test_key_lookups_use_the_index(self):
        """PostgreSQL 直接比较 CHAR 列与文本参数时不走索引。查找定长键须经过 SqlDialect.Key 或 AnyKey。"""
        # Upsert 的条件只用于 SQL Server，旧库导入只用于 SQLite，两处都不会在 PostgreSQL 上执行。
        direct = re.compile(r'(?<!")\b(?:host_key|record_key|token_hash|lease_id)\s*(?:=\s*@|=\s*ANY|IN\s+@)',
                            re.IGNORECASE)
        folder = PROJECTS[INFRA].parent
        for path in folder.rglob("*.cs"):
            if {"bin", "obj"}.intersection(path.relative_to(folder).parts) or path.name == "LegacyImporter.cs":
                continue
            with self.subTest(path=path.relative_to(ROOT)):
                self.assertEqual(direct.findall(path.read_text(encoding="utf-8-sig")), [])

    def test_client_has_no_gateway_dependencies(self):
        """网关依赖只能存在于各自适配层，普通 SDK 不引用第三方包和 ASP.NET Core。"""
        sdk = ElementTree.parse(PROJECTS["Orbit.Client"])
        for tag in ("PackageReference", "FrameworkReference"):
            self.assertFalse(list(sdk.iter(tag)))
        for project, required, excluded in (
            ("Orbit.Yarp", "Yarp.ReverseProxy", "Ocelot"),
            ("Orbit.Ocelot", "Ocelot", "Yarp.ReverseProxy"),
        ):
            packages = {item.get("Include") for item in ElementTree.parse(PROJECTS[project]).iter("PackageReference")}
            self.assertIn(required, packages)
            self.assertNotIn(excluded, packages)

    def test_dependency_boundaries(self):
        # 除项目引用外，还检查直接包引用和 using，避免把 SQL 驱动引入领域层。宿主扩展也用于不含 ASP.NET Core 的后台程序。
        for name in (DOMAIN, APP, HOST, "Orbit.Client", "Orbit.Extensions"):
            forbidden = ("Dapper",) + (CORE_EXCLUDES if name != HOST else ())
            for path, dependency in dependencies(PROJECTS[name]):
                for prefix in forbidden:
                    if (dependency + ".").casefold().startswith(prefix.casefold() + "."):
                        self.fail(f"{path.relative_to(ROOT)} 不应直接引用 {dependency}")


if __name__ == "__main__":
    unittest.main(verbosity=2)
