"""比对 Orbit 路由与 OpenAPI 契约。基础检查仅使用标准库，安装 PyYAML 后额外验证结构。"""

from pathlib import Path
import re
import unittest
from xml.etree import ElementTree

try:
    import yaml
except ImportError:
    yaml = None


ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "src" / "Orbit"
SPEC = (ROOT / "docs" / "openapi.yaml").read_text(encoding="utf-8")


def registered_operations():
    """收集当前宿主使用的静态 MapGroup 与 MapXxx 声明，展开发布申请的状态转换路由。"""
    files = [HOST / "Program.cs", *HOST.glob("Http/**/*Endpoints.cs"), *HOST.glob("Security/*Endpoints.cs")]
    sources = [path.read_text(encoding="utf-8-sig") for path in files]
    groups = {"app": ""}
    # 跨文件传递的 RouteGroupBuilder 在各模块中沿用注册变量名。
    assignments = re.findall(r'var (\w+) = (\w+)\.MapGroup\("([^"]*)"\)', "\n".join(sources))
    while assignments:
        remaining = []
        for name, parent, suffix in assignments:
            if parent not in groups:
                remaining.append((name, parent, suffix))
                continue
            target = groups[parent] + suffix
            if name in groups and groups[name] != target:
                raise AssertionError(f"路由组 {name} 对应多条路径，请显式扩展检查器")
            groups[name] = target
        if len(remaining) == len(assignments):
            raise AssertionError(f"无法解析路由组 {remaining}")
        assignments = remaining

    route = re.compile(r'(\w+)\.Map(Get|Post|Put|Patch|Delete)\("([^"]*)"(?:\s*\+\s*(\w+))?\s*,')
    for source in sources:
        for parent, verb, suffix, variable in route.findall(source):
            values = [""]
            if variable:
                options = re.search(r'foreach \(var ' + re.escape(variable) + r' in new\[\] \{([^}]+)\}', source)
                if not options:
                    raise AssertionError(f"无法展开路由变量 {variable}")
                values = re.findall(r'"([^"]+)"', options[1])
            for value in values:
                yield verb.lower(), groups[parent] + suffix.replace(":long}", "}") + value


class OpenApiTests(unittest.TestCase):
    """编译前即可发现漏写端点、文档残留、重复标识和失效引用。"""

    def test_translated_contract(self):
        """可翻译文案和标签，不能改变路径、字段名、状态码或请求模型。"""
        english = (ROOT / "docs" / "openapi.en.yaml").read_text(encoding="utf-8")
        for pattern in (r"^  (/\S+):$", r"^      operationId: (\w+)$", r"#/components/([\w/]+)"):
            self.assertCountEqual(re.findall(pattern, SPEC, re.M), re.findall(pattern, english, re.M))
        if yaml:
            def contract(value):
                if isinstance(value, list):
                    return [contract(item) for item in value]
                if isinstance(value, dict):
                    # description 也可能是业务字段。只有文案字符串和标签数组可不同。
                    return {key: None if (key in ("title", "description", "summary") and isinstance(item, str))
                            or (key == "tags" and isinstance(item, list)) else contract(item)
                            for key, item in value.items()}
                return value
            self.assertEqual(contract(yaml.safe_load(SPEC)), contract(yaml.safe_load(english)))

    def test_every_method_and_path_is_documented_once(self):
        expected = list(registered_operations())
        documented = []
        current = None
        for line in SPEC.splitlines():
            if match := re.fullmatch(r"  (/[^ ]+):", line):
                current = match[1]
            if match := re.fullmatch(r"    (get|post|put|patch|delete):", line):
                documented.append((match[1], current))
        self.assertCountEqual(documented, expected)
        self.assertEqual(len(documented), len(set(documented)))
        identifiers = re.findall(r"^      operationId: (\w+)$", SPEC, re.MULTILINE)
        self.assertEqual(len(identifiers), len(documented))
        self.assertEqual(len(set(identifiers)), len(documented))

    def test_error_codes_match_everywhere(self):
        """服务端、SDK 和两份文档中的错误码及状态码必须一致。错误码发布后不能改名，修改此处前先确认兼容性。"""
        kinds = {"Invalid": "400", "Missing": "404", "Conflict": "409", "TooLarge": "413", "Unavailable": "503"}
        declaration = re.compile(r'public static readonly \w+ (\w+) = new\("(\w+)", (?:Failure\.)?(\w+)\);')
        server = [row for path in ("src/Orbit.Domain/Common/ErrorCode.cs", "src/Orbit/Http/ApiErrorCode.cs")
                  for row in declaration.findall((ROOT / path).read_text(encoding="utf-8"))]
        expected = {code: kinds.get(kind, kind) for _, code, kind in server}
        self.assertEqual(len(expected), len(server), "错误码重复")
        for field, code, _ in server:
            self.assertRegex(code, r"^[a-z][a-z0-9_]{0,63}$")
            self.assertEqual(field, "".join(part.capitalize() for part in code.split("_")))
        for name in ("errors.md", "errors.en.md"):
            rows = re.findall(r"^\| `(\w+)` \| (\d{3}) \|", (ROOT / "docs" / name).read_text(encoding="utf-8"), re.M)
            self.assertEqual(len(rows), len(dict(rows)), name)
            self.assertEqual(dict(rows), expected, name)
        client = re.findall(r'HTTP (\d{3})。[^\n]*\n    public const string (\w+) = "(\w+)";',
                            (ROOT / "src/Orbit.Client/OrbitErrorCodes.cs").read_text(encoding="utf-8"))
        self.assertEqual({code: status for status, _, code in client}, expected)
        self.assertEqual({(field, code) for _, field, code in client}, {(field, code) for field, code, _ in server})
        # 未使用的错误码会误导调用方。
        source = "\n".join(path.read_text(encoding="utf-8-sig") for path in (ROOT / "src").rglob("*.cs")
                           if not {"bin", "obj"}.intersection(path.relative_to(ROOT).parts))
        for field, code, _ in server:
            self.assertRegex(source, rf"(?:ErrorCode\.|[ (>]){field}(?:\.Name|, )", code)

    def test_component_references_and_release_version(self):
        version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//Version")
        self.assertIn(f"\n  version: {version}\n", SPEC)
        component = None
        declared = set()
        for line in SPEC.split("\ncomponents:\n", 1)[1].splitlines():
            if match := re.fullmatch(r"  (\w+):", line):
                component = match[1]
            if match := re.match(r"^    (\w+):", line):
                pointer = (component, match[1])
                self.assertNotIn(pointer, declared)
                declared.add(pointer)
        references = re.findall(r"#/components/(\w+)/(\w+)", SPEC)
        self.assertGreater(len(references), 0)
        self.assertFalse(set(references) - declared, "OpenAPI 包含失效的组件引用")

    @unittest.skipUnless(yaml, "安装 PyYAML 可检查请求模型、权限声明和路径参数")
    def test_parsed_operations_and_schemas(self):
        doc = yaml.safe_load(SPEC)
        schemas = doc["components"]["schemas"]
        self.assertNotIn("content", schemas["ConfigMetadata"]["properties"])
        self.assertNotIn("token", schemas["Account"]["properties"])
        self.assertNotIn("content", schemas["ReleaseSummary"]["properties"])
        self.assertEqual(schemas["Overview"]["properties"]["configs"]["items"]["$ref"],
                         "#/components/schemas/ConfigMetadata")
        for name, schema in schemas.items():
            with self.subTest(schema=name):
                self.assertFalse(set(schema.get("required", [])) - schema.get("properties", {}).keys())
        for verb, path in registered_operations():
            with self.subTest(method=verb, path=path):
                section = doc["paths"][path]
                operation = section[verb]
                self.assertTrue(operation["summary"])
                self.assertTrue(any(status.startswith("2") for status in operation["responses"]))
                if path in ("/health", "/health/live", "/health/read", "/api/v1/session"):
                    self.assertEqual(operation["security"], [])
                else:
                    self.assertTrue(operation.get("security", doc["security"]))
                    self.assertIn("401", operation["responses"])
                    self.assertIn("403", operation["responses"])
                parameters = section.get("parameters", []) + operation.get("parameters", [])
                names = set()
                for parameter in parameters:
                    if "$ref" in parameter:
                        parameter = doc["components"]["parameters"][parameter["$ref"].split("/")[-1]]
                    if parameter["in"] == "path":
                        self.assertTrue(parameter["required"])
                        names.add(parameter["name"])
                self.assertEqual(names, set(re.findall(r"\{(\w+)\}", path)))
                if "requestBody" in operation:
                    ref = operation["requestBody"]["content"]["application/json"]["schema"]["$ref"]
                    self.assertFalse(schemas[ref.split("/")[-1]]["additionalProperties"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
