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
}
PROJECTS = {name: ROOT / "src" / name / (name + ".csproj") for name in ALLOWED}
CORE_EXCLUDES = (
    "Microsoft.NET.Sdk.Web", "Microsoft.AspNetCore", "System.Data",
    "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "Microsoft.Data.SqlClient",
    "Npgsql", "MySqlConnector", "MySql", "Oracle.ManagedDataAccess", "SQLitePCLRaw",
)


def references(file, element, attribute):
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
    def test_solution(self):
        paths = set(references(ROOT / "Orbit.slnx", "Project", "Path"))
        for project in PROJECTS.values():
            with self.subTest(project=project.stem):
                self.assertTrue(project.is_file(), f"缺少 {project.relative_to(ROOT)}")
                self.assertIn(project, paths)

    def test_project_reference_direction(self):
        for name, project in PROJECTS.items():
            with self.subTest(project=name):
                actual = set(references(project, "ProjectReference", "Include"))
                allowed = {PROJECTS[other] for other in ALLOWED[name]}
                self.assertFalse(actual - allowed, f"不允许的项目引用 {actual - allowed}")
                if name == APP:
                    self.assertIn(PROJECTS[DOMAIN], actual)
                elif name == INFRA:
                    self.assertIn(PROJECTS[APP], actual)
                elif name == HOST:
                    self.assertIn(PROJECTS[INFRA], actual)

    def test_dependency_boundaries(self):
        for name in (DOMAIN, APP, HOST, "Orbit.Client"):
            forbidden = ("Dapper",) + (CORE_EXCLUDES if name != HOST else ())
            for path, dependency in dependencies(PROJECTS[name]):
                for prefix in forbidden:
                    if (dependency + ".").casefold().startswith(prefix.casefold() + "."):
                        self.fail(f"{path.relative_to(ROOT)} 不应直接引用 {dependency}")


if __name__ == "__main__":
    unittest.main(verbosity=2)
