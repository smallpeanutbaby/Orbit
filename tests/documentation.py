"""在 CI 检查仓库内文档链接、图片、版本号和脚本示例，外部网址不发请求。"""
from collections import Counter
import json
from pathlib import Path
import re
import unittest
from urllib.parse import unquote
from xml.etree import ElementTree


ROOT = Path(__file__).resolve().parents[1]
READMES = (ROOT / "README.md", ROOT / "README.en.md")
PACKAGES = [*sorted(ROOT.glob("packaging/*.md")), ROOT / "sdk/python/README.md", ROOT / "sdk/node/README.md"]
GUIDES = [*ROOT.glob("CONTRIBUTING*.md"), *ROOT.glob("docs/**/*.md"), *ROOT.glob("deploy/**/*.md")]


class Documentation(unittest.TestCase):
    def test_local_links_and_fences(self):
        for path in [*READMES, *GUIDES]:
            source = path.read_text(encoding="utf-8")
            with self.subTest(document=path.name):
                self.assertEqual(len(re.findall(r"^```", source, re.MULTILINE)) % 2, 0)
                for target in re.findall(r'\]\(([^)]+)\)|(?:href|src)="([^"]+)"', source):
                    link = unquote(target[0] or target[1]).split("#", 1)[0]
                    if not link or "://" in link:
                        continue
                    local = (path.parent / link).resolve()
                    self.assertTrue(local.is_relative_to(ROOT) and local.exists(), link)

    def test_bilingual_guides(self):
        """两份文档互相可达，正文中的站内导航、契约与截图保持当前语言。"""
        for path in [*READMES, *GUIDES]:
            with self.subTest(document=path.relative_to(ROOT)):
                english = path.name.endswith(".en.md")
                other = path.with_suffix("").with_suffix(".md") if english else path.with_suffix(".en.md")
                source = path.read_text(encoding="utf-8")
                links = re.findall(r'(?:\]\(|href=")([^)"#]+)', source)
                self.assertIn(other.name, links)
                for link in links:
                    if "://" in link or link == other.name:
                        continue
                    if link.endswith((".md", ".png", "openapi.yaml", "openapi.en.yaml")):
                        self.assertEqual(".en." in Path(link).name, english, link)

    def test_gateway_examples_and_package_version(self):
        """客户端版本单独维护。两个语言版本的安装、注册和启动示例应逐字一致。"""
        version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//OrbitPackageVersion")
        snippets, hosting = [], []
        for suffix, readme in zip((".md", ".en.md"), READMES):
            client = (ROOT / "docs" / ("client" + suffix)).read_text(encoding="utf-8")
            guide = (ROOT / "docs" / ("gateways" + suffix)).read_text(encoding="utf-8")
            self.assertIn("NuGet " + version, readme.read_text(encoding="utf-8"))
            self.assertIn("OrbitHub.Client --version " + version, client)
            self.assertIn("OrbitHub.Yarp --version " + version, guide)
            snippets.append(re.findall(r"^```.*?^```$", guide, re.M | re.S))
            host = (ROOT / "docs" / ("hosting" + suffix)).read_text(encoding="utf-8")
            self.assertIn("OrbitHub.Extensions --version " + version, host)
            hosting.append(re.findall(r"^```.*?^```$", host, re.M | re.S))
        self.assertTrue(snippets[0])
        self.assertEqual(*snippets)
        self.assertEqual(*hosting)

    def test_feature_review_totals(self):
        """复核表中的每一项只能归入一种状态，避免扩充清单后仍引用旧统计。"""
        review = (ROOT / "docs/comparison.md").read_text(encoding="utf-8")
        labels = ["已实现", "部分", "未实现", "设计差异"]
        sections = {block.splitlines()[0]: block for block in re.split(r"^## ", review, flags=re.M)[1:]}
        counts = Counter()
        for title, expected in re.findall(r"^\| \[([^\]]+)\]\(#[^)]+\) \| ([\d |]+)\|$", sections["复查结果"], re.M):
            rows = [line.split("|")[2].strip().split("。")[0]
                    for line in sections[title].splitlines() if line.startswith("| ")][2:]
            self.assertTrue(rows)
            self.assertLessEqual(set(rows), set(labels))
            actual = Counter(rows)
            self.assertEqual([actual[k] for k in labels], [int(x) for x in expected.split("|")], title)
            counts.update(actual)
        self.assertTrue(counts)
        self.assertIn(f"{sum(counts.values())} 个操作场景", sections["复查结果"])
        self.assertIn("| 合计 | " + " | ".join(str(counts[k]) for k in labels) + " |", sections["复查结果"])

    def test_console_assets(self):
        """静态入口随宿主分发，页面引用和 CSS 背景必须能从同一目录读取。"""
        root = ROOT / "src/Orbit/wwwroot"
        page = (root / "index.html").read_text(encoding="utf-8")
        files = re.findall(r'(?:src|href)="([^"#]+\.(?:js|css|svg))"', page)
        for filename in files:
            self.assertTrue((root / filename).is_file(), filename)
            if filename.endswith(".css"):
                css = (root / filename).read_text(encoding="utf-8")
                for asset in re.findall(r"""url\(['"]?([^'")]+)['"]?\)""", css):
                    self.assertTrue((root / asset).is_file(), asset)

    def test_homepage_tracks_release(self):
        version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//Version")
        for path in READMES:
            with self.subTest(document=path.name):
                source = path.read_text(encoding="utf-8")
                self.assertIn(version, source)
                previews = re.findall(r'!\[[^\]]+\]\((docs/images/[^)]+\.png)\)', source)
                self.assertGreaterEqual(len(previews), 1)
                for name in previews:
                    image = (ROOT / name).read_bytes()
                    self.assertTrue(image.startswith(b"\x89PNG\r\n\x1a\n"))
                    self.assertGreater(int.from_bytes(image[16:20], "big"), 0)
                    self.assertGreater(int.from_bytes(image[20:24], "big"), 0)

    def test_guides_track_release(self):
        """写明适用版本的指南跟随服务端版本。其余提到的版本必须公开发布过，不出现内部开发版的编号。"""
        version = ElementTree.parse(ROOT / "Directory.Build.props").findtext(".//Version")
        upgrade = (ROOT / "docs/upgrade.md").read_text(encoding="utf-8")
        released = {"0.0.1", *re.findall(r"^### (\d+\.\d+\.\d+)$", upgrade, re.M)}
        self.assertIn(version, released)
        for name in ("architecture", "comparison", "gateways", "review", "settings"):
            for suffix in (".md", ".en.md"):
                self.assertIn(version, (ROOT / "docs" / (name + suffix)).read_text(encoding="utf-8"), name + suffix)
        mention = re.compile(r"(?:Orbit|开发版|服务端|server|build)\s+v?(\d+\.\d+(?:\.\d+)?)\b")
        for path in [*READMES, *GUIDES]:
            with self.subTest(document=path.name):
                self.assertLessEqual(set(mention.findall(path.read_text(encoding="utf-8"))), released)

    def test_readme_languages(self):
        """中英文首页需能互相切换，并提供相同的启动和测试命令。"""
        chinese, english = (path.read_text(encoding="utf-8") for path in READMES)
        self.assertIn('<a href="README.en.md">', chinese)
        self.assertIn('<a href="README.md">', english)
        bash = re.compile(r"^```bash\n(.*?)^```$", re.MULTILINE | re.DOTALL)
        commands = bash.findall(chinese)
        self.assertTrue(commands)
        self.assertEqual(commands, bash.findall(english))
        code = re.compile(r"^```(?:csharp|json)\n.*?^```$", re.MULTILINE | re.DOTALL)
        self.assertEqual(code.findall(chinese), code.findall(english))

    def test_package_guides(self):
        """包说明随包发布后不能修改。先中文后英文，两部分的代码应一致，且不含仓库外无法打开的链接。"""
        self.assertTrue(PACKAGES)
        for path in PACKAGES:
            with self.subTest(document=path.name):
                source = path.read_text(encoding="utf-8")
                chinese, english = source.split("\n# English guide\n")
                self.assertIn("\n# 中文说明\n", chinese)
                code = re.compile(r"^```.*?^```$", re.MULTILINE | re.DOTALL)
                self.assertTrue(code.findall(chinese))
                self.assertEqual(code.findall(chinese), code.findall(english))
                self.assertEqual(re.findall(r"\]\((?!https://)[^)]*\)|github\.com", source), [])

    def test_sdk_packages(self):
        """Python 和 Node.js 使用相同的包名。包说明中的示例与两种语言的使用说明一致，许可证随包分发。"""
        python = (ROOT / "sdk/python/pyproject.toml").read_text(encoding="utf-8")
        node = json.loads((ROOT / "sdk/node/package.json").read_text(encoding="utf-8"))
        self.assertIn(f'\nname = "{node["name"]}"\n', python)
        guides = [(ROOT / "docs" / name).read_text(encoding="utf-8") for name in ("sdks.md", "sdks.en.md")]
        # Node.js 包尚未发布到 npm，说明中只能出现从源码安装的命令。
        pack = f"npm pack ./Orbit/sdk/node && npm install ./{node['name']}-{node['version']}.tgz"
        for folder, language, install in (("python", "python", f"pip install {node['name']}"), ("node", "js", pack)):
            source = (ROOT / "sdk" / folder / "README.md").read_text(encoding="utf-8")
            example = re.search(rf"^```{language}\n.*?^```$", source, re.M | re.S)[0]
            for text in (source, *guides):
                self.assertIn(example, text)
                self.assertIn(install + "\n", text)
            self.assertEqual((ROOT / "sdk" / folder / "LICENSE").read_bytes(), (ROOT / "LICENSE").read_bytes())


if __name__ == "__main__":
    unittest.main(verbosity=2)
